using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Workspace.Lsp;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;

namespace Boo.Workspace;

/// <summary>
/// What's expected of a code editor besides colouring: folding blocks, highlighting a bracket's or brace's
/// pair, auto-closing ( [ { " ' `, deleting the whole pair with Backspace, opening a block on Enter between braces,
/// commenting lines (Ctrl+/) and underlining errors sent by the language server. Works for the main editor and
/// the side ones.
/// </summary>
public sealed class EditorAssist
{
    private readonly TextEditor _ed;
    private readonly Func<string?> _path;
    private readonly Func<string, IReadOnlyList<LspDiagnostic>> _diagnostics;
    private FoldingManager? _folding;
    private TextDocument? _foldingDoc;
    private readonly DispatcherTimer _foldTimer;
    private (int A, int B)? _pair;

    public EditorAssist(TextEditor editor, Func<string?> path, Func<string, IReadOnlyList<LspDiagnostic>> diagnostics)
    {
        _ed = editor;
        _path = path;
        _diagnostics = diagnostics;
        _foldTimer = new DispatcherTimer(DispatcherPriority.Background, editor.Dispatcher) { Interval = TimeSpan.FromMilliseconds(700) };
        _foldTimer.Tick += (_, _) => { _foldTimer.Stop(); UpdateFoldings(); };

        // The folding margin, with the theme's colours (AvalonEdit paints it black and white).
        editor.SetResourceReference(FoldingMargin.FoldingMarkerBrushProperty, "TextFaint");
        editor.SetResourceReference(FoldingMargin.FoldingMarkerBackgroundBrushProperty, "CodeBg");
        editor.SetResourceReference(FoldingMargin.SelectedFoldingMarkerBrushProperty, "Text");
        editor.SetResourceReference(FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, "Panel");
        var tv = editor.TextArea.TextView;
        tv.BackgroundRenderers.Add(new PairRenderer(this));
        tv.BackgroundRenderers.Add(new DiagnosticRenderer(this));
        editor.TextArea.Caret.PositionChanged += (_, _) => UpdatePair();
        editor.TextArea.TextEntering += OnTextEntering;
        editor.TextArea.TextEntered += OnTextEntered;
        editor.TextArea.PreviewKeyDown += OnPreviewKeyDown;
        // Folding is tied to a document. If the editor switches documents and something asks to measure the text before
        // DocumentChanged arrives (or an earlier handler fails and DocumentChanged never arrives), AvalonEdit throws
        // «Invalid document» on every measure and the window hangs. That's why it's released as soon as the text
        // view changes document (the first thing that happens) and set again in DocumentChanged.
        tv.DocumentChanged += (_, _) => DropStaleFolding();
        editor.DocumentChanged += (_, _) => { ResetFolding(); UpdatePair(); };
        editor.TextChanged += (_, _) => { _foldTimer.Stop(); _foldTimer.Start(); };
        ResetFolding();
        lock (All) { All.RemoveAll(w => !w.TryGetTarget(out _)); All.Add(new WeakReference<EditorAssist>(this)); }
    }

    private static readonly List<WeakReference<EditorAssist>> All = [];

    /// <summary>
    /// Safety net: AvalonEdit threw «Invalid document» or «Invalid TextView» while measuring (folding from another
    /// document). Every editor is fixed: the wrong folding is removed and the right one set again. Without this,
    /// measuring fails again and again and the window stops responding.
    /// </summary>
    public static int RepairAll()
    {
        List<EditorAssist> live;
        lock (All) live = [.. All.Select(w => w.TryGetTarget(out var a) ? a : null).OfType<EditorAssist>()];
        int fixedCount = 0;
        foreach (var a in live)
        {
            try { if (a.Repair()) fixedCount++; }
            catch (Exception ex) { Services.BooLog.Error("arreglar el plegado", ex); }
        }
        return fixedCount;
    }

    private bool Repair()
    {
        var tv = _ed.TextArea.TextView;
        bool broken = _folding is not null && (_foldingDoc != tv.Document || _foldingDoc != _ed.Document);
        // Folding generators that aren't ours (left over from a previous install).
        var strays = tv.ElementGenerators.OfType<FoldingElementGenerator>().Where(g => _folding is null || g.FoldingManager != _folding).ToList();
        if (!broken && strays.Count == 0) return false;
        foreach (var g in strays) tv.ElementGenerators.Remove(g);
        if (_folding is not null) { try { FoldingManager.Uninstall(_folding); } catch { } }
        _folding = null;
        _foldingDoc = null;
        if (_ed.Document is not null && _ed.Document == tv.Document) ResetFolding();
        tv.Redraw();
        Services.BooLog.Info($"folding fixed in {Path.GetFileName(_path() ?? "(no file)")}");
        return true;
    }

    /// <summary>The text view already shows another document: the previous one's folding is removed now, before any measure.</summary>
    private void DropStaleFolding()
    {
        if (_folding is null || _foldingDoc == _ed.TextArea.TextView.Document) return;
        try { FoldingManager.Uninstall(_folding); }
        catch (Exception ex) { Services.BooLog.Error("soltar el plegado", ex); }
        _folding = null;
        _foldingDoc = null;
    }

    /// <summary>Repaints the squiggles (new errors arrived).</summary>
    public void RefreshDiagnostics() => _ed.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);

    private string Ext => Path.GetExtension(_path() ?? "").ToLowerInvariant();

    // ───────────── Folding ─────────────

    private void ResetFolding()
    {
        if (_folding is not null && _foldingDoc != _ed.Document)
        {
            FoldingManager.Uninstall(_folding);
            _folding = null;
        }
        _foldingDoc = _ed.Document;
        if (_ed.Document is null) return;
        // Only if the view already shows this document: otherwise folding would be born tied to one while the view measures another.
        if (_ed.TextArea.Document != _ed.Document || _ed.TextArea.TextView.Document != _ed.Document) { _foldingDoc = null; return; }
        _folding ??= FoldingManager.Install(_ed.TextArea);
        UpdateFoldings();
    }

    private void UpdateFoldings()
    {
        if (_folding is null || _ed.Document is not { } doc || doc != _foldingDoc) return;
        if (doc.TextLength > 2_000_000) { _folding.Clear(); return; }
        try
        {
            var ext = Ext;
            IEnumerable<NewFolding> folds = ext switch
            {
                ".xml" or ".xaml" or ".axaml" or ".csproj" or ".fsproj" or ".vbproj" or ".props" or ".targets" or ".config" or ".resx" or ".svg"
                    => XmlFolds(doc),
                ".py" or ".pyw" or ".yml" or ".yaml" or ".fs" or ".fsx" or ".coffee" or ".pug" => IndentFolds(doc),
                ".html" or ".htm" or ".vue" or ".svelte" => [.. XmlFolds(doc), .. BraceFolds(doc)],
                _ => BraceFolds(doc),
            };
            _folding.UpdateFoldings(folds.Where(f => f.EndOffset > f.StartOffset).OrderBy(f => f.StartOffset), -1);
        }
        catch (Exception ex) { Services.BooLog.Error("fold blocks", ex); }
    }

    private static IEnumerable<NewFolding> XmlFolds(TextDocument doc)
    {
        var strategy = new XmlFoldingStrategy { ShowAttributesWhenFolded = false };
        try { return strategy.CreateNewFoldings(doc, out _); }
        catch { return []; } // XML a medio escribir
    }

    /// <summary>{ … } spanning several lines (not counting those in strings and comments), and #region … #endregion.</summary>
    private static List<NewFolding> BraceFolds(TextDocument doc)
    {
        var text = doc.Text;
        var list = new List<NewFolding>();
        var open = new Stack<int>();
        var regions = new Stack<(int Offset, string Name)>();
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == '\\') { i++; continue; }
                if (c == quote || c == '\n' && quote != '`') quote = '\0';
                continue;
            }
            switch (c)
            {
                case '"' or '\'' or '`':
                    quote = c;
                    break;
                case '/' when i + 1 < text.Length && text[i + 1] == '/':
                    while (i < text.Length && text[i] != '\n') i++;
                    break;
                case '/' when i + 1 < text.Length && text[i + 1] == '*':
                {
                    int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) return list;
                    if (doc.GetLineByOffset(i).LineNumber != doc.GetLineByOffset(end).LineNumber)
                        list.Add(new NewFolding(i, end + 2) { Name = "/* … */" });
                    i = end + 1;
                    break;
                }
                case '#' when IsLineStart(text, i):
                {
                    int eol = text.IndexOf('\n', i);
                    var line = (eol < 0 ? text[i..] : text[i..eol]).TrimEnd();
                    if (line.StartsWith("#region")) regions.Push((i, line.Length > 8 ? line[8..].Trim() : "region"));
                    else if (line.StartsWith("#endregion") && regions.Count > 0)
                    {
                        var (start, name) = regions.Pop();
                        list.Add(new NewFolding(start, eol < 0 ? text.Length : eol) { Name = name, DefaultClosed = false });
                    }
                    break;
                }
                case '{' or '[':
                    open.Push(i);
                    break;
                case '}' or ']' when open.Count > 0:
                {
                    int start = open.Pop();
                    if (doc.GetLineByOffset(start).LineNumber != doc.GetLineByOffset(i).LineNumber)
                        list.Add(new NewFolding(start, i + 1) { Name = text[start] == '{' ? "{ … }" : "[ … ]" });
                    break;
                }
            }
        }
        return list;
    }

    private static bool IsLineStart(string text, int i)
    {
        for (int j = i - 1; j >= 0 && text[j] != '\n'; j--)
            if (!char.IsWhiteSpace(text[j])) return false;
        return true;
    }

    /// <summary>Python, YAML, F#…: a block is what's indented more than the line that opens it.</summary>
    private static List<NewFolding> IndentFolds(TextDocument doc)
    {
        var list = new List<NewFolding>();
        int Indent(DocumentLine l)
        {
            int n = 0;
            for (int o = l.Offset; o < l.EndOffset; o++)
            {
                char c = doc.GetCharAt(o);
                if (c == ' ') n++; else if (c == '\t') n += 4; else return n;
            }
            return -1; // empty
        }
        var stack = new Stack<(DocumentLine Line, int Indent)>();
        DocumentLine? lastText = null;
        for (int n = 1; n <= doc.LineCount; n++)
        {
            var line = doc.GetLineByNumber(n);
            int ind = Indent(line);
            if (ind < 0) continue;
            while (stack.Count > 0 && ind <= stack.Peek().Indent)
            {
                var (start, _) = stack.Pop();
                if (lastText is not null && lastText.LineNumber > start.LineNumber)
                    list.Add(new NewFolding(start.EndOffset, lastText.EndOffset) { Name = " …" });
            }
            stack.Push((line, ind));
            lastText = line;
        }
        while (stack.Count > 0)
        {
            var (start, _) = stack.Pop();
            if (lastText is not null && lastText.LineNumber > start.LineNumber)
                list.Add(new NewFolding(start.EndOffset, lastText.EndOffset) { Name = " …" });
        }
        return list;
    }

    /// <summary>Fold or unfold all blocks.</summary>
    public void FoldAll(bool fold)
    {
        if (_folding is null) return;
        foreach (var f in _folding.AllFoldings) f.IsFolded = fold;
    }

    // ───────────── The pair of ( [ { ─────────────

    private static readonly string Opens = "([{", Closes = ")]}";

    private void UpdatePair()
    {
        var old = _pair;
        _pair = FindPair();
        if (old != _pair) _ed.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    private (int, int)? FindPair()
    {
        if (_ed.Document is not { } doc) return null;
        int caret = _ed.CaretOffset;
        foreach (int at in new[] { caret - 1, caret })
        {
            if (at < 0 || at >= doc.TextLength) continue;
            char c = doc.GetCharAt(at);
            int o = Opens.IndexOf(c), cl = Closes.IndexOf(c);
            if (o >= 0 && Scan(doc, at, Opens[o], Closes[o], +1) is { } m1) return (at, m1);
            if (cl >= 0 && Scan(doc, at, Closes[cl], Opens[cl], -1) is { } m2) return (m2, at);
        }
        return null;
    }

    private static int? Scan(TextDocument doc, int from, char self, char other, int dir)
    {
        int depth = 0;
        for (int i = from + dir, steps = 0; i >= 0 && i < doc.TextLength && steps < 50_000; i += dir, steps++)
        {
            char c = doc.GetCharAt(i);
            if (c == self) depth++;
            else if (c == other && depth-- == 0) return i;
        }
        return null;
    }

    private sealed class PairRenderer(EditorAssist owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Selection;

        public void Draw(TextView textView, DrawingContext dc)
        {
            if (owner._pair is not { } p) return;
            // Grey (not the cursor's colour, which is the accent: otherwise the cursor can't be told from the box) and inset
            // one pixel on each side, so there's room between the box and the next character to see the cursor.
            var ink = (owner._ed.TryFindResource("Text") as SolidColorBrush)?.Color ?? Colors.White;
            var fill = new SolidColorBrush(Color.FromArgb(38, ink.R, ink.G, ink.B));
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(120, ink.R, ink.G, ink.B)), 1);
            fill.Freeze();
            pen.Freeze();
            foreach (int at in new[] { p.A, p.B })
                foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(textView, new TextSegment { StartOffset = at, Length = 1 }))
                    dc.DrawRoundedRectangle(fill, pen, new Rect(r.X + 1.5, r.Y + 1.5, Math.Max(1, r.Width - 3), Math.Max(1, r.Height - 3)), 2, 2);
        }
    }

    // ───────────── Auto-close ( [ { " ' ` ─────────────

    private static readonly Dictionary<char, char> Pairs = new() { ['('] = ')', ['['] = ']', ['{'] = '}', ['"'] = '"', ['\''] = '\'', ['`'] = '`' };

    private bool QuotesAllowed(char q)
    {
        var ext = Ext;
        if (ext is ".md" or ".txt" or ".markdown" or ".rst" or "") return false;
        if (q == '\'' && ext is ".vb" or ".rs" or ".ml" or ".fs" or ".lisp" or ".clj") return false; // a VB comment; Rust lifetimes
        if (q == '`' && ext is not (".js" or ".jsx" or ".ts" or ".tsx" or ".mjs" or ".cjs" or ".vue" or ".svelte" or ".go" or ".sql" or ".kt" or ".sh"))
            return false;
        return true;
    }

    private char NextChar => _ed.CaretOffset < _ed.Document.TextLength ? _ed.Document.GetCharAt(_ed.CaretOffset) : '\0';
    private char PrevChar(int back = 1) => _ed.CaretOffset - back >= 0 ? _ed.Document.GetCharAt(_ed.CaretOffset - back) : '\0';

    private void OnTextEntering(object sender, TextCompositionEventArgs e)
    {
        // Typing the closer that's right in front: skip over it instead of duplicating it.
        if (e.Text.Length != 1 || _ed.SelectionLength > 0) return;
        char c = e.Text[0];
        if ((Closes.Contains(c) || c is '"' or '\'' or '`') && NextChar == c)
        {
            if (c is '"' or '\'' or '`' && !QuotesAllowed(c)) return;
            _ed.CaretOffset++;
            e.Handled = true;
        }
    }

    private void OnTextEntered(object sender, TextCompositionEventArgs e)
    {
        if (e.Text.Length != 1 || !Pairs.TryGetValue(e.Text[0], out var close)) return;
        char c = e.Text[0];
        char next = NextChar;
        // Only before a space, end of line, a closer or punctuation: nothing is inserted in the middle of a word.
        if (!(next == '\0' || char.IsWhiteSpace(next) || Closes.Contains(next) || next is ';' or ',' or ':' or '.' or '>')) return;
        if (c is '"' or '\'' or '`')
        {
            if (!QuotesAllowed(c)) return;
            char before = PrevChar(2);
            if (char.IsLetterOrDigit(before) || before == c || before == '\\') return; // «don't», «""», escapes
        }
        int caret = _ed.CaretOffset;
        _ed.Document.Insert(caret, close.ToString());
        _ed.CaretOffset = caret;
    }

    /// <summary>A suggestion list is open (Tab belongs to it).</summary>
    public Func<bool>? Busy { get; set; }

    /// <summary>
    /// Tab after a snippet prefix («for», «ctor», «rfc»…) or an Emmet abbreviation in HTML («ul>li*3»):
    /// it turns into code. Otherwise Tab does what it always does.
    /// </summary>
#if DEBUG
    public bool DevExpand() => TryExpand();
#endif

    private bool TryExpand()
    {
        if (_path() is not { } path || _ed.Document is not { } doc) return false;
        var lang = Completion.Languages.Detect(path);
        int caret = _ed.CaretOffset;
        var line = doc.GetLineByOffset(caret);
        var before = doc.GetText(line.Offset, caret - line.Offset);
        int i = before.Length;
        while (i > 0 && (char.IsLetterOrDigit(before[i - 1]) || before[i - 1] == '_')) i--;
        var word = before[i..];
        if (word.Length > 0 && (i == 0 || !(before[i - 1] is '.' or '$' or '@' or '#')))
            if (Completion.Snippets.For(lang).FirstOrDefault(s => s.Prefix == word) is { } snippet)
            {
                Completion.Snippets.Insert(_ed.TextArea, snippet, line.Offset + i);
                return true;
            }

        var ext = Ext;
        bool jsx = ext is ".jsx" or ".tsx";
        if (!(jsx || ext is ".html" or ".htm" or ".razor" or ".cshtml" or ".vue" or ".svelte" or ".astro" or ".php" or ".erb" or ".hbs" or ".njk")) return false;
        var abbr = Completion.Snippets.EmmetCandidate(before);
        if (abbr.Length == 0) return false;
        if (jsx)
        {
            // In JSX only where markup goes: at the start of a line, after «(», «>» or «return ».
            var rest = before[..^abbr.Length].TrimEnd();
            if (!(rest.Length == 0 || rest.EndsWith('(') || rest.EndsWith('>') || rest.EndsWith("return"))) return false;
        }
        if (Completion.Snippets.Emmet(abbr, jsx) is not { } body) return false;
        Completion.Snippets.InsertBody(_ed.TextArea, body, caret - abbr.Length, abbr.Length);
        return true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None && _ed.SelectionLength == 0 && !_ed.IsReadOnly
            && !(Busy?.Invoke() ?? false) && _ed.TextArea.StackedInputHandlers.IsEmpty)
        {
            try { if (TryExpand()) { e.Handled = true; return; } }
            catch (Exception ex) { Services.BooLog.Error("expandir fragmento", ex); }
        }
        if (_ed.SelectionLength > 0 || _ed.IsReadOnly || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Back)
        {
            // «(|)» + Backspace: both go.
            char a = PrevChar(), b = NextChar;
            if (a != '\0' && Pairs.TryGetValue(a, out var close) && close == b)
            {
                _ed.Document.Remove(_ed.CaretOffset - 1, 2);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Enter)
        {
            // «{|}» + Enter: the closer moves down a line and the cursor stays inside, indented.
            char a = PrevChar(), b = NextChar;
            if (a is '{' or '[' or '(' && Pairs[a] == b)
            {
                var line = _ed.Document.GetLineByOffset(_ed.CaretOffset);
                var lineText = _ed.Document.GetText(line);
                var indent = new string(lineText.TakeWhile(char.IsWhiteSpace).ToArray());
                var unit = _ed.Options.IndentationString;
                int caret = _ed.CaretOffset;
                var nl = _ed.Document.Text.Contains("\r\n") ? "\r\n" : "\n";
                _ed.Document.Insert(caret, nl + indent + unit + nl + indent);
                _ed.CaretOffset = caret + nl.Length + indent.Length + unit.Length;
                e.Handled = true;
            }
        }
    }

    // ───────────── Comment (Ctrl+/) ─────────────

    /// <summary>How a line is commented in this file: «//», «#», «--»… or a pair for markup («<!--», «-->»).</summary>
    private (string Start, string? End) CommentTokens() => Ext switch
    {
        ".py" or ".pyw" or ".rb" or ".sh" or ".bash" or ".zsh" or ".ps1" or ".psm1" or ".yml" or ".yaml" or ".toml" or ".r" or ".ex" or ".exs"
            or ".pl" or ".dockerfile" or ".gitignore" or ".env" or ".conf" or ".nim" or ".cmake" => ("#", null),
        ".sql" or ".lua" or ".hs" or ".elm" => ("--", null),
        ".vb" => ("'", null),
        ".ini" or ".cfg" or ".clj" or ".lisp" => (";", null),
        ".bat" or ".cmd" => ("REM ", null),
        ".html" or ".htm" or ".xml" or ".xaml" or ".axaml" or ".csproj" or ".fsproj" or ".vbproj" or ".props" or ".targets" or ".config"
            or ".svg" or ".md" or ".vue" or ".svelte" or ".resx" => ("<!--", "-->"),
        ".razor" or ".cshtml" => ("@*", "*@"),
        ".css" => ("/*", "*/"),
        ".fs" or ".fsx" => ("//", null),
        _ when Path.GetFileName(_path() ?? "").StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) => ("#", null),
        _ => ("//", null),
    };

    /// <summary>Comments or uncomments the selected lines (or the cursor's).</summary>
    public void ToggleComment()
    {
        if (_ed.Document is not { } doc || _ed.IsReadOnly) return;
        var (start, end) = CommentTokens();
        var first = doc.GetLineByOffset(_ed.SelectionStart);
        var last = doc.GetLineByOffset(_ed.SelectionStart + _ed.SelectionLength);
        if (_ed.SelectionLength > 0 && last.Offset == _ed.SelectionStart + _ed.SelectionLength && last.LineNumber > first.LineNumber)
            last = last.PreviousLine; // the selection ends at the start of a line: that one doesn't count
        var lines = Enumerable.Range(first.LineNumber, last.LineNumber - first.LineNumber + 1).Select(doc.GetLineByNumber)
            .Where(l => doc.GetText(l).Trim().Length > 0).ToList();
        if (lines.Count == 0) return;

        bool allCommented = lines.All(l => doc.GetText(l).TrimStart().StartsWith(start.TrimEnd(), StringComparison.Ordinal));
        int minIndent = lines.Min(l => doc.GetText(l).TakeWhile(char.IsWhiteSpace).Count());
        doc.BeginUpdate();
        try
        {
            foreach (var l in Enumerable.Reverse(lines))
            {
                var text = doc.GetText(l);
                int ind = text.TakeWhile(char.IsWhiteSpace).Count();
                if (allCommented)
                {
                    if (end is not null)
                    {
                        int e = text.LastIndexOf(end, StringComparison.Ordinal);
                        if (e > ind) doc.Remove(l.Offset + e - (e > 0 && text[e - 1] == ' ' ? 1 : 0), end.Length + (e > 0 && text[e - 1] == ' ' ? 1 : 0));
                    }
                    var tok = start.TrimEnd();
                    int len = tok.Length + (text.Length > ind + tok.Length && text[ind + tok.Length] == ' ' ? 1 : 0);
                    doc.Remove(l.Offset + ind, len);
                }
                else
                {
                    if (end is not null) doc.Insert(l.EndOffset, " " + end);
                    doc.Insert(l.Offset + minIndent, start.EndsWith(' ') ? start : start + " ");
                }
            }
        }
        finally { doc.EndUpdate(); }
    }

    // ───────────── Underlined errors ─────────────

    /// <summary>The error or warning at that position (the most serious), or null.</summary>
    public LspDiagnostic? DiagnosticAt(int offset)
    {
        if (_path() is not { } path || _ed.Document is not { } doc) return null;
        return _diagnostics(path)
            .Where(d => { var (s, e) = Offsets(doc, d.Range); return offset >= s && offset <= Math.Max(e, s + 1); })
            .OrderBy(d => d.Severity).FirstOrDefault();
    }

    public static (int Start, int End) Offsets(TextDocument doc, LspRange r)
    {
        int At(int line, int ch)
        {
            if (line >= doc.LineCount) return doc.TextLength;
            var l = doc.GetLineByNumber(Math.Max(1, line + 1));
            return l.Offset + Math.Clamp(ch, 0, l.Length);
        }
        int s = At(r.StartLine, r.StartChar), e = At(r.EndLine, r.EndChar);
        return (s, Math.Max(s, e));
    }

    private sealed class DiagnosticRenderer(EditorAssist owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Selection;

        public void Draw(TextView textView, DrawingContext dc)
        {
            if (owner._path() is not { } path || textView.Document is not { } doc || !textView.VisualLinesValid) return;
            var list = owner._diagnostics(path);
            if (list.Count == 0) return;
            var visible = textView.VisualLines;
            if (visible.Count == 0) return;
            int firstLine = visible[0].FirstDocumentLine.LineNumber - 1, lastLine = visible[^1].LastDocumentLine.LineNumber - 1;

            foreach (var d in list.OrderByDescending(d => d.Severity)) // errors on top
            {
                if (d.Range.EndLine < firstLine || d.Range.StartLine > lastLine) continue;
                var (s, e) = Offsets(doc, d.Range);
                if (e <= s)
                {
                    // No width: the word there (or one character).
                    e = s;
                    while (e < doc.TextLength && (char.IsLetterOrDigit(doc.GetCharAt(e)) || doc.GetCharAt(e) == '_')) e++;
                    if (e == s) e = Math.Min(doc.TextLength, s + 1);
                    if (e == s && s > 0) s--;
                }
                var brush = Brush(d.Severity);
                var pen = new Pen(brush, d.Severity <= 2 ? 1.2 : 1) { DashStyle = d.Severity >= 3 ? DashStyles.Dot : DashStyles.Solid };
                pen.Freeze();
                foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(textView, new TextSegment { StartOffset = s, EndOffset = e }))
                {
                    if (d.Severity >= 3) { dc.DrawLine(pen, new Point(r.Left, r.Bottom - 1), new Point(r.Right, r.Bottom - 1)); continue; }
                    // Zigzag under the text
                    var g = new StreamGeometry();
                    using (var ctx = g.Open())
                    {
                        double y = r.Bottom - 1.5, x = r.Left;
                        ctx.BeginFigure(new Point(x, y), false, false);
                        bool up = true;
                        while (x < r.Right)
                        {
                            x = Math.Min(x + 2, r.Right);
                            ctx.LineTo(new Point(x, up ? y - 2 : y), true, false);
                            up = !up;
                        }
                    }
                    g.Freeze();
                    dc.DrawGeometry(null, pen, g);
                }
            }
        }

        private Brush Brush(int severity)
        {
            if (severity <= 1 && owner._ed.TryFindResource("Err") is Brush err) return err;
            if (severity == 2) return new SolidColorBrush(owner._ed.TryFindResource("SynMeta") is Color c ? c : Color.FromRgb(0xE5, 0xA2, 0x4A));
            return owner._ed.TryFindResource("TextFaint") as Brush ?? Brushes.Gray;
        }
    }
}
