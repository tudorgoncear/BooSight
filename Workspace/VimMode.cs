using System.Text;
using System.Windows;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;

namespace Boo.Workspace;

/// <summary>
/// Vim mode for the editor: the everyday stuff, so whoever uses it doesn't have to relearn.
/// Normal, insert, visual and visual line modes; counts (3dw), operators with motions and text objects
/// (d, c, y, &gt;, &lt; with w b e W B E 0 ^ $ gg G j k h l f t F T ; , % { } iw aw i" i( …), p P x X D C Y s S J r ~ u Ctrl+R,
/// «.» to repeat, search / ? n N * #, and :w :q :wq :x :number. With Ctrl, everything still belongs to BooSight (Ctrl+S, Ctrl+K…).
/// </summary>
public sealed class VimMode
{
    private enum Mode { Normal, Insert, Visual, VisualLine, CommandLine }

    private readonly TextEditor _ed;
    private readonly Action _save;
    private readonly Action _close;
    private readonly Action<string?> _status;

    private Mode _mode = Mode.Normal;
    private string _pending = "";
    private string _cmdline = "";
    private int _visualAnchor;
    private int _desiredColumn = -1;
    private (string Text, bool Linewise) _register = ("", false);
    private string? _search;
    private bool _searchBackward;
    private (char Kind, char Target)? _lastFind;

    // «.»: the keys of the last change (and what was typed if it ended in insert mode).
    private List<string>? _lastChange;
    private List<string>? _recording;
    private bool _replaying;
    private bool _commandIsChange;
    private TextDocument? _groupDoc; // document with the «insert» undo group open

    /// <summary>Everything typed in one visit to insert is undone at once, as in Vim.</summary>
    private void OpenGroup() { CloseGroup(); _groupDoc = Doc; _groupDoc?.UndoStack.StartUndoGroup(); }

    private void CloseGroup()
    {
        try { _groupDoc?.UndoStack.EndUndoGroup(); } catch (InvalidOperationException) { }
        _groupDoc = null;
    }

    /// <summary>Copy and paste with the Windows clipboard (VS Code's vim.useSystemClipboard).</summary>
    public bool UseSystemClipboard { get; set; }

    public bool Enabled { get; private set; }

    public VimMode(TextEditor editor, Action save, Action close, Action<string?> status)
    {
        _ed = editor;
        _save = save;
        _close = close;
        _status = status;
        _ed.TextArea.PreviewKeyDown += OnKeyDown;
        _ed.TextArea.PreviewTextInput += OnTextInput;
        _ed.DocumentChanged += (_, _) => { CloseGroup(); _pending = ""; if (Enabled) SetMode(Mode.Normal); };
    }

    public void Enable(bool on)
    {
        Enabled = on;
        _pending = "";
        if (on) SetMode(Mode.Normal);
        else { CloseGroup(); _ed.TextArea.OverstrikeMode = false; _status(null); }
    }

    // ─────────────────────────── Input ───────────────────────────

    private TextDocument? Doc => _ed.Document;
    private int Caret { get => _ed.TextArea.Caret.Offset; set => _ed.TextArea.Caret.Offset = Math.Clamp(value, 0, Doc!.TextLength); }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (!Enabled || Doc is null || _ed.IsReadOnly && _mode == Mode.Insert) return;
        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Esc (o Ctrl+[) vuelve siempre a normal.
        if (key == Key.Escape || (key == Key.OemOpenBrackets && mods == ModifierKeys.Control))
        {
            if (_mode == Mode.Insert)
            {
                Record("<esc>");
                FinishRecording();
                CloseGroup();
                // When leaving insert the cursor stays on the last character typed.
                var line = Doc.GetLineByOffset(Caret);
                if (Caret > line.Offset) Caret--;
            }
            _pending = "";
            _cmdline = "";
            _ed.TextArea.ClearSelection();
            SetMode(Mode.Normal);
            e.Handled = _mode != Mode.Insert;
            return;
        }

        if (_mode == Mode.Insert)
        {
            // What's typed goes to the editor as is; it's only recorded for «.».
            if (mods == ModifierKeys.None)
            {
                if (key == Key.Back) Record("<bs>");
                else if (key == Key.Delete) Record("<del>");
                else if (key == Key.Enter) Record("<cr>");
                else if (key == Key.Tab) Record("<tab>");
            }
            return;
        }

        if (_mode == Mode.CommandLine)
        {
            e.Handled = true;
            if (key == Key.Enter) RunCommandLine();
            else if (key == Key.Back)
            {
                if (_cmdline.Length <= 1) { _cmdline = ""; SetMode(Mode.Normal); }
                else { _cmdline = _cmdline[..^1]; _status(_cmdline); }
            }
            return;
        }

        // Normal and visual: Ctrl+R, Ctrl+D, Ctrl+U belong to Vim; the rest of the Ctrl combinations belong to BooSight.
        if (mods == ModifierKeys.Control)
        {
            switch (key)
            {
                case Key.R: Repeat(Math.Max(1, CountOf(_pending)), () => { if (Doc.UndoStack.CanRedo) Doc.UndoStack.Redo(); }); _pending = ""; ClampNormal(); e.Handled = true; break;
                case Key.D: MoveBy(HalfPage()); e.Handled = true; break;
                case Key.U: MoveBy(-HalfPage()); e.Handled = true; break;
            }
            return;
        }
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return;

        // Keys without text that mustn't edit in normal mode.
        switch (key)
        {
            case Key.Enter: e.Handled = true; Feed("+"); break;
            case Key.Back: e.Handled = true; Feed("h"); break;
            case Key.Delete: e.Handled = true; Feed("x"); break;
            case Key.Tab: e.Handled = true; break;
        }
    }

    private void OnTextInput(object sender, TextCompositionEventArgs e)
    {
        if (!Enabled || Doc is null || string.IsNullOrEmpty(e.Text)) return;
        if (_mode == Mode.Insert) { Record(e.Text); return; }
        e.Handled = true;
        if (_mode == Mode.CommandLine) { _cmdline += e.Text; _status(_cmdline); return; }
        foreach (var ch in e.Text) Feed(ch.ToString());
    }

    /// <summary>A key in normal or visual. They accumulate until they form a complete command («2dw», «ci(»…).</summary>
    private void Feed(string key)
    {
        if (Doc is null) return;
        _pending += key;
        _commandIsChange = false;
        var start = _pending;
        bool wasVisual = _mode is Mode.Visual or Mode.VisualLine;

        // Undo can't go inside an edit step: it's separate.
        if (!wasVisual && System.Text.RegularExpressions.Regex.IsMatch(_pending, @"^[1-9]?\d*u$"))
        {
            Repeat(Math.Max(1, CountOf(_pending)), () => { if (Doc.UndoStack.CanUndo) Doc.UndoStack.Undo(); });
            _pending = "";
            ClampNormal();
            _status(StatusText());
            return;
        }
        bool done;
        Doc.BeginUpdate(); // one command = one undo step
        try { done = _mode is Mode.Visual or Mode.VisualLine ? Visual(_pending) : Normal(_pending); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { done = true; }
        finally { Doc.EndUpdate(); }

        if (!done) { _status(StatusText()); return; }
        _pending = "";
        if (_commandIsChange && !_replaying && !wasVisual)
        {
            if (_mode == Mode.Insert) _recording = [start];
            else _lastChange = [start];
        }
        if (_mode is Mode.Normal) ClampNormal();
        _status(StatusText());
    }

    private void Record(string token) => _recording?.Add(token);

    private void FinishRecording()
    {
        if (_recording is not null && !_replaying) _lastChange = _recording;
        _recording = null;
    }

    // ─────────────────────────── Modes ───────────────────────────

    private void SetMode(Mode m)
    {
        _mode = m;
        _ed.TextArea.OverstrikeMode = m is Mode.Normal or Mode.Visual or Mode.VisualLine; // block cursor
        if (m == Mode.Normal) ClampNormal();
        _status(StatusText());
    }

    private string StatusText() => _mode switch
    {
        Mode.Insert => Loc.T("-- INSERT --"),
        Mode.Visual => "-- VISUAL --" + Tail(),
        Mode.VisualLine => Loc.T("-- VISUAL LINE --") + Tail(),
        Mode.CommandLine => _cmdline,
        _ => "NORMAL" + Tail(),
    };

    private string Tail() => _pending.Length > 0 ? "   " + _pending : "";

    private void EnterInsert(int at)
    {
        Caret = at;
        _commandIsChange = true;
        OpenGroup();
        SetMode(Mode.Insert);
    }

    /// <summary>In normal mode the cursor is always on a character, never past the last one on the line.</summary>
    private void ClampNormal()
    {
        if (Doc is null || _mode != Mode.Normal) return;
        var line = Doc.GetLineByOffset(Caret);
        if (line.Length > 0 && Caret >= line.EndOffset) Caret = line.EndOffset - 1;
    }

    // ─────────────────────────── Normal ───────────────────────────

    /// <summary>Runs the command if it's complete. Returns false if keys are missing.</summary>
    private bool Normal(string k)
    {
        var doc = Doc!;
        int i = 0;
        int count1 = ReadCount(k, ref i);
        if (i >= k.Length) return false;
        char c = k[i];
        string rest = k[(i + 1)..];
        int n = Math.Max(1, count1);

        // Operators: d c y > <
        if (c is 'd' or 'c' or 'y' or '>' or '<')
        {
            int j = 0;
            int count2 = ReadCount(rest, ref j);
            if (j >= rest.Length) return false;
            string motion = rest[j..];
            int total = Math.Max(1, count1) * Math.Max(1, count2);
            if (motion[0] == c) // dd, cc, yy, >>, <<
            {
                var first = doc.GetLineByOffset(Caret);
                var last = doc.GetLineByNumber(Math.Min(doc.LineCount, first.LineNumber + total - 1));
                Operate(c, first.Offset, last.EndOffset, linewise: true);
                return true;
            }
            var range = OperatorRange(c, motion, total, count2 > 0 || count1 > 0, out bool more);
            if (more) return false;
            if (range is { } r) Operate(c, r.Start, r.End, r.Linewise);
            return true;
        }

        switch (c)
        {
            case 'i': EnterInsert(Caret); return true;
            case 'a': { var l = doc.GetLineByOffset(Caret); EnterInsert(Math.Min(Caret + 1, l.EndOffset)); return true; }
            case 'I': EnterInsert(FirstNonBlank(doc.GetLineByOffset(Caret))); return true;
            case 'A': EnterInsert(doc.GetLineByOffset(Caret).EndOffset); return true;
            case 'o': OpenLine(below: true); return true;
            case 'O': OpenLine(below: false); return true;
            case 'v': _visualAnchor = Caret; SetMode(Mode.Visual); UpdateVisual(); return true;
            case 'V': _visualAnchor = Caret; SetMode(Mode.VisualLine); UpdateVisual(); return true;
            case 'x': return Normal($"{n}dl");
            case 'X': return Normal($"{n}dh");
            case 'D': return Normal($"{n}d$");
            case 'C': return Normal($"{n}c$");
            case 's': return Normal($"{n}cl");
            case 'S': return Normal($"{n}cc");
            case 'Y': return Normal($"{n}yy");
            case 'p': case 'P': Put(after: c == 'p', n); return true;
            case 'J': JoinLines(Math.Max(2, n)); return true;
            case '~': ToggleCase(n); return true;
            case '.': RepeatLastChange(n); return true;
            case 'r':
                if (rest.Length == 0) return false;
                ReplaceChars(rest[0], n);
                return true;
            case ':': _cmdline = ":"; _mode = Mode.CommandLine; _status(_cmdline); return true;
            case '/': case '?': _cmdline = c.ToString(); _mode = Mode.CommandLine; _status(_cmdline); return true;
            case 'n': case 'N': SearchNext(c == 'N', n); return true;
            case '*': case '#': SearchWord(backward: c == '#'); return true;
            case 'z':
                if (rest.Length == 0) return false;
                if (rest[0] == 'z') _ed.ScrollTo(doc.GetLineByOffset(Caret).LineNumber, 0);
                return true;
        }

        // If it isn't a command, it's a motion.
        var target = Move(k[i..], count1, Caret, forOperator: false, out _, out _, out bool needMore);
        if (needMore) return false;
        if (target is { } t) { Caret = t; }
        return true;
    }

    /// <summary>Leading count («3», «12»). A lone «0» isn't a count: it means go to the start of the line.</summary>
    private static int ReadCount(string s, ref int i)
    {
        int start = i;
        while (i < s.Length && char.IsAsciiDigit(s[i]) && !(i == start && s[i] == '0')) i++;
        // Capped: holding down a number mustn't overflow or repeat something a billion times.
        return i > start ? (int.TryParse(s[start..i], out var n) ? Math.Min(n, 9999) : 9999) : 0;
    }

    private static int CountOf(string s) { int i = 0; return ReadCount(s, ref i); }

    private static void Repeat(int n, Action a) { for (int k = 0; k < n; k++) a(); }

    // ─────────────────────────── Movements ───────────────────────────

    /// <summary>
    /// Where a motion goes. <paramref name="linewise"/>: the operator takes whole lines (j, k, G…);
    /// <paramref name="inclusive"/>: the target character is included (e, $, f, %…).
    /// </summary>
    private int? Move(string m, int count, int from, bool forOperator, out bool linewise, out bool inclusive, out bool needMore)
    {
        var doc = Doc!;
        linewise = inclusive = needMore = false;
        int n = Math.Max(1, count);
        var line = doc.GetLineByOffset(from);
        int col = from - line.Offset;
        char c = m[0];

        switch (c)
        {
            case 'h': _desiredColumn = -1; return Math.Max(line.Offset, from - n);
            case 'l': case ' ':
                _desiredColumn = -1;
                return Math.Min(forOperator ? line.EndOffset : Math.Max(line.Offset, line.EndOffset - 1), from + n);
            case 'j': case 'k': case '+': case '-':
            {
                linewise = true;
                int dir = c is 'j' or '+' ? 1 : -1;
                int target = Math.Clamp(line.LineNumber + dir * n, 1, doc.LineCount);
                var tl = doc.GetLineByNumber(target);
                if (c is '+' or '-') return FirstNonBlank(tl);
                if (_desiredColumn < 0) _desiredColumn = col;
                return tl.Offset + Math.Min(_desiredColumn, Math.Max(0, tl.Length - (forOperator ? 0 : 1)));
            }
            case '0': _desiredColumn = -1; return line.Offset;
            case '^': _desiredColumn = -1; return FirstNonBlank(line);
            case '$':
            {
                inclusive = true;
                var tl = doc.GetLineByNumber(Math.Min(doc.LineCount, line.LineNumber + n - 1));
                _desiredColumn = int.MaxValue;
                return forOperator ? tl.EndOffset - (tl.Length > 0 ? 1 : 0) : Math.Max(tl.Offset, tl.EndOffset - 1);
            }
            case 'G':
            {
                linewise = true;
                var tl = doc.GetLineByNumber(count > 0 ? Math.Min(count, doc.LineCount) : doc.LineCount);
                return FirstNonBlank(tl);
            }
            case 'g':
                if (m.Length < 2) { needMore = true; return null; }
                if (m[1] == 'g') { linewise = true; return FirstNonBlank(doc.GetLineByNumber(Math.Clamp(Math.Max(1, count), 1, doc.LineCount))); }
                if (m[1] == 'e') { inclusive = true; int p = from; for (int k = 0; k < n; k++) p = WordEndBack(p); return p; }
                return null;
            case 'w': case 'W':
            {
                bool big = c == 'W';
                int p = from;
                for (int k = 0; k < n; k++) p = NextWordStart(p, big);
                // «dw» on the last word of the line doesn't take the line break.
                var pl = doc.GetLineByOffset(p);
                if (forOperator && pl.LineNumber > line.LineNumber && p <= FirstNonBlank(pl) && pl.PreviousLine is { } before)
                    p = Math.Max(from, before.EndOffset);
                return p;
            }
            case 'b': case 'B': { int p = from; for (int k = 0; k < n; k++) p = PrevWordStart(p, c == 'B'); return p; }
            case 'e': case 'E': { inclusive = true; int p = from; for (int k = 0; k < n; k++) p = WordEnd(p, c == 'E'); return p; }
            case 'f': case 't': case 'F': case 'T':
                if (m.Length < 2) { needMore = true; return null; }
                _lastFind = (c, m[1]);
                inclusive = c is 'f' or 't';
                return Find(c, m[1], from, n);
            case ';': case ',':
                if (_lastFind is not { } lf) return null;
                var kind = c == ';' ? lf.Kind : Flip(lf.Kind);
                inclusive = kind is 'f' or 't';
                return Find(kind, lf.Target, from, n, repeat: true);
            case '%': inclusive = true; return MatchBracket(from);
            case '}': { int p = from; for (int k = 0; k < n; k++) p = Paragraph(p, 1); return p; }
            case '{': { int p = from; for (int k = 0; k < n; k++) p = Paragraph(p, -1); return p; }
            case 'H': case 'L': case 'M':
            {
                linewise = true;
                var lines = _ed.TextArea.TextView.VisualLines;
                if (lines.Count == 0) return from;
                var vl = c == 'H' ? lines[0] : c == 'L' ? lines[^1] : lines[lines.Count / 2];
                return FirstNonBlank(vl.FirstDocumentLine);
            }
        }
        return null;
    }

    private static char Flip(char k) => k switch { 'f' => 'F', 'F' => 'f', 't' => 'T', _ => 't' };

    private static int Kind(char ch, bool big) =>
        char.IsWhiteSpace(ch) ? 0 : big ? 1 : char.IsLetterOrDigit(ch) || ch == '_' ? 1 : 2;

    private int NextWordStart(int p, bool big)
    {
        var t = Doc!;
        int len = t.TextLength;
        if (p >= len) return len;
        int k = Kind(t.GetCharAt(p), big);
        if (k != 0) while (p < len && Kind(t.GetCharAt(p), big) == k) p++;
        while (p < len && char.IsWhiteSpace(t.GetCharAt(p)))
        {
            // An empty line is also a «word»: w stops on it.
            if (t.GetCharAt(p) == '\n' && p + 1 < len && t.GetCharAt(p + 1) is '\r' or '\n') return p + 1;
            p++;
        }
        return p;
    }

    private int PrevWordStart(int p, bool big)
    {
        var t = Doc!;
        if (p <= 0) return 0;
        p--;
        while (p > 0 && char.IsWhiteSpace(t.GetCharAt(p))) p--;
        int k = Kind(t.GetCharAt(p), big);
        while (p > 0 && Kind(t.GetCharAt(p - 1), big) == k) p--;
        return p;
    }

    private int WordEnd(int p, bool big)
    {
        var t = Doc!;
        int len = t.TextLength;
        if (p >= len - 1) return Math.Max(0, len - 1);
        p++;
        while (p < len && char.IsWhiteSpace(t.GetCharAt(p))) p++;
        if (p >= len) return len - 1;
        int k = Kind(t.GetCharAt(p), big);
        while (p + 1 < len && Kind(t.GetCharAt(p + 1), big) == k) p++;
        return p;
    }

    private int WordEndBack(int p)
    {
        var t = Doc!;
        if (p <= 0) return 0;
        int k = Kind(t.GetCharAt(p), false);
        while (p > 0 && k != 0 && Kind(t.GetCharAt(p), false) == k) p--;
        while (p > 0 && char.IsWhiteSpace(t.GetCharAt(p))) p--;
        return p;
    }

    private int? Find(char kind, char target, int from, int n, bool repeat = false)
    {
        var doc = Doc!;
        var line = doc.GetLineByOffset(from);
        int p = from;
        bool forward = kind is 'f' or 't';
        // «;» after a t: if it's already right before the character, jump to the next one.
        if (repeat && kind == 't') p++;
        if (repeat && kind == 'T') p--;
        for (int k = 0; k < n; k++)
        {
            int q = p;
            do q += forward ? 1 : -1;
            while (q >= line.Offset && q < line.EndOffset && doc.GetCharAt(q) != target);
            if (q < line.Offset || q >= line.EndOffset) return null;
            p = q;
        }
        return kind switch { 't' => p - 1, 'T' => p + 1, _ => p };
    }

    private int? MatchBracket(int from)
    {
        var doc = Doc!;
        var line = doc.GetLineByOffset(from);
        const string open = "([{", close = ")]}";
        int p = from;
        while (p < line.EndOffset && open.IndexOf(doc.GetCharAt(p)) < 0 && close.IndexOf(doc.GetCharAt(p)) < 0) p++;
        if (p >= line.EndOffset) return null;
        char ch = doc.GetCharAt(p);
        int oi = open.IndexOf(ch), ci = close.IndexOf(ch);
        char o = oi >= 0 ? ch : open[ci], cl = oi >= 0 ? close[oi] : ch;
        int dir = oi >= 0 ? 1 : -1, depth = 0;
        for (int q = p; q >= 0 && q < doc.TextLength; q += dir)
        {
            char x = doc.GetCharAt(q);
            if (x == o) depth += dir;
            else if (x == cl) depth -= dir;
            if (depth == 0) return q;
        }
        return null;
    }

    private int Paragraph(int from, int dir)
    {
        var doc = Doc!;
        int ln = doc.GetLineByOffset(from).LineNumber;
        bool Blank(int l) => string.IsNullOrWhiteSpace(doc.GetText(doc.GetLineByNumber(l)));
        while (ln + dir >= 1 && ln + dir <= doc.LineCount && Blank(ln)) ln += dir;
        while (ln + dir >= 1 && ln + dir <= doc.LineCount && !Blank(ln)) ln += dir;
        var line = doc.GetLineByNumber(ln);
        return dir > 0 && ln == doc.LineCount && !Blank(ln) ? line.EndOffset : line.Offset;
    }

    private int FirstNonBlank(DocumentLine line)
    {
        int p = line.Offset;
        while (p < line.EndOffset && Doc!.GetCharAt(p) is ' ' or '\t') p++;
        return p;
    }

    private int HalfPage() => Math.Max(1, _ed.TextArea.TextView.VisualLines.Count / 2);

    private void MoveBy(int lines)
    {
        var doc = Doc!;
        var line = doc.GetLineByOffset(Caret);
        var tl = doc.GetLineByNumber(Math.Clamp(line.LineNumber + lines, 1, doc.LineCount));
        Caret = FirstNonBlank(tl);
        _ed.ScrollTo(tl.LineNumber, 0);
        if (_mode is Mode.Visual or Mode.VisualLine) UpdateVisual();
    }

    // ─────────────────────────── Operators ───────────────────────────

    private (int Start, int End, bool Linewise)? OperatorRange(char op, string motion, int count, bool counted, out bool needMore)
    {
        var doc = Doc!;
        needMore = false;
        // Text objects: iw aw i" a( ip…
        if (motion[0] is 'i' or 'a')
        {
            if (motion.Length < 2) { needMore = true; return null; }
            return TextObject(motion[0] == 'a', motion[1], count) is { } o ? (o.Start, o.End, o.Linewise) : null;
        }
        // «cw» in the middle of a word changes to its end, like «ce».
        if (op == 'c' && motion[0] is 'w' or 'W' && !char.IsWhiteSpace(doc.GetCharAt(Math.Min(Caret, doc.TextLength - 1))))
            motion = motion[0] == 'w' ? "e" : "E";

        var target = Move(motion, counted ? count : 0, Caret, forOperator: true, out bool linewise, out bool inclusive, out needMore);
        if (needMore || target is not { } t) return null;
        int a = Math.Min(Caret, t), b = Math.Max(Caret, t);
        if (linewise)
        {
            var la = doc.GetLineByOffset(a);
            var lb = doc.GetLineByOffset(b);
            return (la.Offset, lb.EndOffset, true);
        }
        if (inclusive) b = Math.Min(doc.TextLength, b + 1);
        return (a, b, false);
    }

    private (int Start, int End, bool Linewise)? TextObject(bool around, char what, int count)
    {
        var doc = Doc!;
        int p = Math.Min(Caret, Math.Max(0, doc.TextLength - 1));
        switch (what)
        {
            case 'w': case 'W':
            {
                bool big = what == 'W';
                int k = Kind(doc.GetCharAt(p), big);
                int s = p, e = p;
                while (s > 0 && Kind(doc.GetCharAt(s - 1), big) == k && doc.GetCharAt(s - 1) != '\n') s--;
                while (e + 1 < doc.TextLength && Kind(doc.GetCharAt(e + 1), big) == k && doc.GetCharAt(e + 1) != '\n') e++;
                e++;
                if (around)
                {
                    int e2 = e;
                    while (e2 < doc.TextLength && doc.GetCharAt(e2) is ' ' or '\t') e2++;
                    if (e2 > e) e = e2;
                    else while (s > 0 && doc.GetCharAt(s - 1) is ' ' or '\t') s--;
                }
                return (s, e, false);
            }
            case '"': case '\'': case '`':
            {
                // The line's quotes go in pairs; the one surrounding the cursor counts or, failing that, the next.
                var line = doc.GetLineByOffset(p);
                var text = doc.GetText(line);
                int col = p - line.Offset;
                var marks = Enumerable.Range(0, text.Length).Where(x => text[x] == what && (x == 0 || text[x - 1] != '\\')).ToList();
                int open = -1, close = -1;
                for (int q = 0; q + 1 < marks.Count; q += 2)
                    if (col <= marks[q + 1]) { open = marks[q]; close = marks[q + 1]; break; }
                if (open < 0) return null;
                return (line.Offset + open + (around ? 0 : 1), line.Offset + close + (around ? 1 : 0), false);
            }
            case '(': case ')': case 'b': return Pair('(', ')', around, p);
            case '[': case ']': return Pair('[', ']', around, p);
            case '{': case '}': case 'B': return Pair('{', '}', around, p);
            case '<': case '>': return Pair('<', '>', around, p);
            case 'p':
            {
                int s = Paragraph(p + 1, -1), e = Paragraph(p, 1);
                var ls = doc.GetLineByOffset(s);
                var le = doc.GetLineByOffset(Math.Max(s, e - 1));
                return (ls.Offset, le.EndOffset, true);
            }
        }
        return null;
    }

    private (int, int, bool)? Pair(char open, char close, bool around, int p)
    {
        var doc = Doc!;
        int depth = 0, s = -1;
        for (int q = p; q >= 0; q--)
        {
            char x = doc.GetCharAt(q);
            if (x == close && q != p) depth++;
            else if (x == open) { if (depth == 0) { s = q; break; } depth--; }
        }
        if (s < 0) return null;
        depth = 0;
        for (int q = s + 1; q < doc.TextLength; q++)
        {
            char x = doc.GetCharAt(q);
            if (x == open) depth++;
            else if (x == close) { if (depth == 0) return around ? (s, q + 1, false) : (s + 1, q, false); depth--; }
        }
        return null;
    }

    private void Operate(char op, int start, int end, bool linewise)
    {
        var doc = Doc!;
        if (end < start) (start, end) = (end, start);
        start = Math.Clamp(start, 0, doc.TextLength);
        end = Math.Clamp(end, 0, doc.TextLength);

        if (linewise)
        {
            var first = doc.GetLineByOffset(start);
            var last = doc.GetLineByOffset(Math.Max(start, end));
            start = first.Offset;
            end = last.EndOffset;
            if (op is '>' or '<') { Indent(first.LineNumber, last.LineNumber, op == '>'); _commandIsChange = true; return; }
            var text = doc.GetText(start, end - start) + "\n";
            SetRegister(text, true);
            if (op == 'y') { Caret = start; return; }
            _commandIsChange = true;
            if (op == 'c')
            {
                var indent = doc.GetText(start, FirstNonBlank(first) - start);
                doc.Replace(start, end - start, indent);
                EnterInsert(start + indent.Length);
                return;
            }
            // d: whole lines with their break (if it's the last one, the preceding break).
            int delStart = start, delEnd = last.NextLine is { } next ? next.Offset : end;
            if (last.NextLine is null && first.PreviousLine is { } prev) delStart = prev.EndOffset;
            doc.Remove(delStart, delEnd - delStart);
            Caret = FirstNonBlank(doc.GetLineByOffset(Math.Min(delStart, doc.TextLength)));
            return;
        }

        if (op is '>' or '<')
        {
            Indent(doc.GetLineByOffset(start).LineNumber, doc.GetLineByOffset(end).LineNumber, op == '>');
            _commandIsChange = true;
            return;
        }
        SetRegister(doc.GetText(start, end - start), false);
        if (op == 'y') { Caret = start; return; }
        _commandIsChange = true;
        doc.Remove(start, end - start);
        if (op == 'c') EnterInsert(start);
        else Caret = start;
    }

    private void SetRegister(string text, bool linewise)
    {
        _register = (text, linewise);
        if (UseSystemClipboard) try { Clipboard.SetText(text); } catch { /* portapapeles ocupado */ }
    }

    private (string Text, bool Linewise) GetRegister()
    {
        if (!UseSystemClipboard) return _register;
        try
        {
            var text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
            return text == _register.Text ? _register : (text, text.EndsWith('\n'));
        }
        catch { return _register; }
    }

    private void Put(bool after, int n)
    {
        var doc = Doc!;
        var (text, linewise) = GetRegister();
        if (text.Length == 0) return;
        _commandIsChange = true;
        var many = string.Concat(Enumerable.Repeat(text, n));
        var line = doc.GetLineByOffset(Caret);
        if (linewise)
        {
            var nl = TextUtilities.GetNewLineFromDocument(doc, line.LineNumber);
            var body = many.Replace("\r\n", "\n").TrimEnd('\n').Replace("\n", nl);
            if (after) { doc.Insert(line.EndOffset, nl + body); Caret = FirstNonBlank(doc.GetLineByNumber(line.LineNumber + 1)); }
            else { doc.Insert(line.Offset, body + nl); Caret = FirstNonBlank(doc.GetLineByNumber(line.LineNumber)); }
            return;
        }
        int at = after && line.Length > 0 ? Math.Min(Caret + 1, line.EndOffset) : Caret;
        doc.Insert(at, many);
        Caret = at + many.Length - 1;
    }

    private void OpenLine(bool below)
    {
        var doc = Doc!;
        var line = doc.GetLineByOffset(Caret);
        var nl = TextUtilities.GetNewLineFromDocument(doc, line.LineNumber);
        var indent = doc.GetText(line.Offset, FirstNonBlank(line) - line.Offset);
        if (below) { doc.Insert(line.EndOffset, nl + indent); Caret = line.EndOffset + nl.Length + indent.Length; }
        else { doc.Insert(line.Offset, indent + nl); Caret = line.Offset + indent.Length; }
        EnterInsert(Caret);
    }

    private void JoinLines(int lines)
    {
        var doc = Doc!;
        _commandIsChange = true;
        for (int k = 1; k < lines; k++)
        {
            var line = doc.GetLineByOffset(Caret);
            if (line.NextLine is not { } next) break;
            int nb = FirstNonBlank(next);
            bool closing = nb < next.EndOffset && doc.GetCharAt(nb) == ')';
            string sep = line.Length == 0 || closing || nb >= next.EndOffset ? "" : " ";
            int trimFrom = line.EndOffset;
            while (trimFrom > line.Offset && doc.GetCharAt(trimFrom - 1) is ' ' or '\t') trimFrom--;
            doc.Replace(trimFrom, nb - trimFrom, sep);
            Caret = trimFrom;
        }
    }

    private void ToggleCase(int n)
    {
        var doc = Doc!;
        var line = doc.GetLineByOffset(Caret);
        int end = Math.Min(line.EndOffset, Caret + n);
        if (end <= Caret) return;
        _commandIsChange = true;
        var s = doc.GetText(Caret, end - Caret);
        var t = new string(s.Select(ch => char.IsUpper(ch) ? char.ToLowerInvariant(ch) : char.ToUpperInvariant(ch)).ToArray());
        doc.Replace(Caret, s.Length, t);
        Caret = end;
    }

    private void ReplaceChars(char ch, int n)
    {
        var doc = Doc!;
        var line = doc.GetLineByOffset(Caret);
        if (Caret + n > line.EndOffset) return;
        _commandIsChange = true;
        doc.Replace(Caret, n, new string(ch, n));
        Caret += n - 1;
    }

    private void Indent(int fromLine, int toLine, bool right)
    {
        var doc = Doc!;
        var opts = _ed.Options;
        string unit = opts.ConvertTabsToSpaces ? new string(' ', opts.IndentationSize) : "\t";
        for (int ln = fromLine; ln <= toLine; ln++)
        {
            var line = doc.GetLineByNumber(ln);
            if (right) { if (line.Length > 0) doc.Insert(line.Offset, unit); continue; }
            int remove = 0;
            while (remove < unit.Length && line.Offset + remove < line.EndOffset && doc.GetCharAt(line.Offset + remove) == ' ') remove++;
            if (remove == 0 && line.Length > 0 && doc.GetCharAt(line.Offset) == '\t') remove = 1;
            if (remove > 0) doc.Remove(line.Offset, remove);
        }
        Caret = FirstNonBlank(doc.GetLineByNumber(fromLine));
    }

    private void RepeatLastChange(int n)
    {
        if (_lastChange is not { Count: > 0 } keys) return;
        _replaying = true;
        try
        {
            for (int k = 0; k < n; k++)
                foreach (var token in keys)
                {
                    if (_mode == Mode.Insert) { ReplayInsert(token); continue; }
                    _pending = ""; // each recorded command starts clean
                    foreach (var ch in token) Feed(ch.ToString());
                }
        }
        finally
        {
            _replaying = false;
            if (_mode == Mode.Insert) { CloseGroup(); SetMode(Mode.Normal); }
        }
    }

    private void ReplayInsert(string token)
    {
        var doc = Doc!;
        switch (token)
        {
            case "<esc>":
                CloseGroup();
                if (Caret > doc.GetLineByOffset(Caret).Offset) Caret--;
                SetMode(Mode.Normal);
                break;
            case "<bs>": if (Caret > 0) doc.Remove(Caret - 1, 1); break;
            case "<del>": if (Caret < doc.TextLength) doc.Remove(Caret, 1); break;
            case "<cr>": { var nl = TextUtilities.GetNewLineFromDocument(doc, doc.GetLineByOffset(Caret).LineNumber); doc.Insert(Caret, nl); break; }
            case "<tab>": doc.Insert(Caret, _ed.Options.IndentationString); break;
            default: doc.Insert(Caret, token); break;
        }
    }

    // ─────────────────────────── Visual ───────────────────────────

    private bool Visual(string k)
    {
        var doc = Doc!;
        int i = 0;
        int count = ReadCount(k, ref i);
        if (i >= k.Length) return false;
        char c = k[i];
        var (s, e) = VisualRange();
        bool line = _mode == Mode.VisualLine;
        switch (c)
        {
            case 'd': case 'x': case 'c': case 'y': case '>': case '<': case 's':
            {
                char op = c is 'x' ? 'd' : c is 's' ? 'c' : c;
                _ed.TextArea.ClearSelection();
                SetMode(Mode.Normal);
                Operate(op, s, e, line);
                return true;
            }
            case 'D': case 'X': case 'Y': case 'C': case 'S': case 'R':
            {
                _ed.TextArea.ClearSelection();
                SetMode(Mode.Normal);
                Operate(c is 'Y' ? 'y' : c is 'D' or 'X' ? 'd' : 'c', doc.GetLineByOffset(s).Offset, doc.GetLineByOffset(Math.Max(s, e - 1)).EndOffset, true);
                return true;
            }
            case '~': case 'u': case 'U':
            {
                var text = doc.GetText(s, e - s);
                var changed = c == 'u' ? text.ToLowerInvariant() : c == 'U' ? text.ToUpperInvariant()
                    : new string(text.Select(ch => char.IsUpper(ch) ? char.ToLowerInvariant(ch) : char.ToUpperInvariant(ch)).ToArray());
                doc.Replace(s, text.Length, changed);
                _commandIsChange = true;
                _ed.TextArea.ClearSelection();
                SetMode(Mode.Normal);
                Caret = s;
                return true;
            }
            case 'p': case 'P':
            {
                var reg = GetRegister();
                doc.Replace(s, e - s, reg.Text);
                _commandIsChange = true;
                _ed.TextArea.ClearSelection();
                SetMode(Mode.Normal);
                return true;
            }
            case 'o': (_visualAnchor, Caret) = (Caret, _visualAnchor); UpdateVisual(); return true;
            case 'v': if (_mode == Mode.Visual) { _ed.TextArea.ClearSelection(); SetMode(Mode.Normal); } else { SetMode(Mode.Visual); UpdateVisual(); } return true;
            case 'V': if (_mode == Mode.VisualLine) { _ed.TextArea.ClearSelection(); SetMode(Mode.Normal); } else { SetMode(Mode.VisualLine); UpdateVisual(); } return true;
            case 'J': { _ed.TextArea.ClearSelection(); SetMode(Mode.Normal); Caret = s; JoinLines(Math.Max(2, doc.GetLineByOffset(e).LineNumber - doc.GetLineByOffset(s).LineNumber + 1)); return true; }
            case 'i': case 'a':
                if (k.Length < i + 2) return false;
                if (TextObject(c == 'a', k[i + 1], 1) is { } o) { _visualAnchor = o.Start; Caret = Math.Max(o.Start, o.End - 1); UpdateVisual(); }
                return true;
        }
        var target = Move(k[i..], count, Caret, forOperator: false, out _, out _, out bool more);
        if (more) return false;
        if (target is { } t) { Caret = t; UpdateVisual(); }
        return true;
    }

    private (int Start, int End) VisualRange()
    {
        var doc = Doc!;
        int a = Math.Min(_visualAnchor, Caret), b = Math.Max(_visualAnchor, Caret);
        if (_mode == Mode.VisualLine) return (doc.GetLineByOffset(a).Offset, doc.GetLineByOffset(b).EndOffset);
        return (a, Math.Min(doc.TextLength, b + 1));
    }

    private void UpdateVisual()
    {
        var (s, e) = VisualRange();
        _ed.TextArea.Selection = ICSharpCode.AvalonEdit.Editing.Selection.Create(_ed.TextArea, s, e);
    }

    // ─────────────────────────── Command line and search ───────────────────────────

    private void RunCommandLine()
    {
        var line = _cmdline;
        _cmdline = "";
        SetMode(Mode.Normal);
        if (line.Length < 1) return;
        if (line[0] is '/' or '?')
        {
            if (line.Length > 1) _search = line[1..];
            _searchBackward = line[0] == '?';
            SearchNext(reverse: false, 1);
            return;
        }
        var cmd = line[1..].Trim();
        if (int.TryParse(cmd, out int ln))
        {
            var target = Doc!.GetLineByNumber(Math.Clamp(ln, 1, Doc.LineCount));
            Caret = FirstNonBlank(target);
            _ed.ScrollTo(target.LineNumber, 0);
            return;
        }
        switch (cmd)
        {
            case "w": case "w!": _save(); _status(Loc.T("Saved")); break;
            case "q": case "q!": _close(); break;
            case "wq": case "x": case "wq!": _save(); _close(); break;
            case "noh": case "nohlsearch": _ed.TextArea.ClearSelection(); break;
            default: _status(Loc.F("I don't know how to do “:{0}” (try :w, :q, :wq or a line number)", cmd)); break;
        }
    }

    private void SearchWord(bool backward)
    {
        var doc = Doc!;
        int p = Math.Min(Caret, Math.Max(0, doc.TextLength - 1));
        if (Kind(doc.GetCharAt(p), false) != 1) return;
        int s = p, e = p;
        while (s > 0 && Kind(doc.GetCharAt(s - 1), false) == 1) s--;
        while (e < doc.TextLength && Kind(doc.GetCharAt(e), false) == 1) e++;
        _search = "\\b" + System.Text.RegularExpressions.Regex.Escape(doc.GetText(s, e - s)) + "\\b";
        _searchBackward = backward;
        SearchNext(false, 1);
    }

    private void SearchNext(bool reverse, int n)
    {
        if (string.IsNullOrEmpty(_search)) return;
        var doc = Doc!;
        var text = doc.Text;
        bool back = _searchBackward ^ reverse;
        // Like «smartcase»: with any uppercase it's case-sensitive; all lowercase, it isn't.
        var opts = _search.Any(char.IsUpper) ? System.Text.RegularExpressions.RegexOptions.None : System.Text.RegularExpressions.RegexOptions.IgnoreCase;
        System.Text.RegularExpressions.Regex rx;
        var limit = TimeSpan.FromMilliseconds(300); // a pattern like (a+)+$ can't hang the editor
        try { rx = new(_search, opts, limit); }
        catch (ArgumentException) { rx = new(System.Text.RegularExpressions.Regex.Escape(_search), opts, limit); }
        List<int> matches;
        try { matches = rx.Matches(text).Select(m => m.Index).ToList(); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { _status(Loc.T("Search too slow: simplify the pattern")); return; }
        if (matches.Count == 0) { _status(Loc.F("Can't find “{0}”", _search)); return; }
        int p = Caret;
        for (int k = 0; k < n; k++)
        {
            int q = back ? matches.LastOrDefault(x => x < p, -1) : matches.FirstOrDefault(x => x > p, -1);
            if (q < 0) q = back ? matches[^1] : matches[0]; // wrap around to the start, like Vim
            p = q;
        }
        Caret = p;
        _ed.ScrollTo(doc.GetLineByOffset(p).LineNumber, 0);
    }
}
