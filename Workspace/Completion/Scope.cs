namespace Boo.Workspace.Completion;

/// <summary>
/// Brace scopes for C-like languages (C#, Java, JS/TS, Go, Rust, PHP…): which { } blocks contain the cursor.
/// Used to avoid suggesting a variable declared inside braces when the cursor is outside them.
/// Braces inside strings and comments are ignored. If the file is half-written, unclosed blocks
/// are considered open until the end.
/// </summary>
public sealed class Scope
{
    private readonly string _masked;
    private readonly List<(int Open, int Close)> _blocks = [];
    private readonly List<(int Open, int Close)> _parens = [];

    public Scope(string text)
    {
        _masked = Mask(text);
        var braces = new Stack<int>();
        var parens = new Stack<int>();
        for (int i = 0; i < _masked.Length; i++)
        {
            switch (_masked[i])
            {
                case '{': braces.Push(i); break;
                case '}': if (braces.Count > 0) _blocks.Add((braces.Pop(), i)); break;
                case '(': parens.Push(i); break;
                case ')': if (parens.Count > 0) _parens.Add((parens.Pop(), i)); break;
            }
        }
        while (braces.Count > 0) _blocks.Add((braces.Pop(), _masked.Length));
        while (parens.Count > 0) _parens.Add((parens.Pop(), _masked.Length));
    }

    /// <summary>Can a variable declared at <paramref name="declIndex"/> be used at <paramref name="caret"/>?</summary>
    public bool IsVisible(int declIndex, int nameLength, int caret)
    {
        // Lambda parameter without parentheses: «context => { … }» or «x => x.Foo»: valid only inside the lambda.
        int a = SkipSpace(declIndex + nameLength);
        if (a < _masked.Length && _masked[a] == ')') a = SkipSpace(a + 1);
        if (a + 1 < _masked.Length && _masked[a] == '=' && _masked[a + 1] == '>')
        {
            int body = SkipSpace(a + 2);
            if (body < _masked.Length && _masked[body] == '{')
            {
                var lambdaBlock = _blocks.FirstOrDefault(b => b.Open == body);
                return caret > lambdaBlock.Open && caret <= lambdaBlock.Close;
            }
            // Expression lambda: until the parenthesis containing it closes.
            var holder = Innermost(_parens, declIndex);
            return caret > body && caret <= (holder?.Close ?? _masked.Length);
        }

        // Parameter (of a method, primary constructor, catch, foreach…): its scope is the block after the «)».
        // Only if the parenthesis is the closest: «.Run(async c => { var x = …; })» has «x» inside a block
        // which is itself inside the parenthesis, and then the block wins.
        var paren = Innermost(_parens, declIndex);
        var nearestBlock = Innermost(_blocks, declIndex);
        if (paren is { } p && (nearestBlock is not { } nb || p.Open > nb.Open))
        {
            int j = SkipSpace(p.Close + 1);
            if (j + 1 < _masked.Length && _masked[j] == '=' && _masked[j + 1] == '>') j = SkipSpace(j + 2);
            j = SkipConstraints(j);
            if (j < _masked.Length && _masked[j] == '{')
            {
                var block = _blocks.FirstOrDefault(b => b.Open == j);
                return caret > block.Open && caret <= block.Close;
            }
            // No braces after (expression lambda, using (…) without a block…): visible inside the same block, afterwards.
            var outer = Innermost(_blocks, p.Open);
            return caret > declIndex && (outer is not { } o || (caret > o.Open && caret <= o.Close));
        }

        // Normal declaration: visible inside its block. If it's a type's body (fields), in the whole block;
        // if it's code (local variables), only after it's declared.
        var scope = Innermost(_blocks, declIndex);
        if (scope is not { } s) return caret > declIndex; // file top level
        if (caret <= s.Open || caret > s.Close) return false;
        return IsTypeBody(s.Open) || caret > declIndex;
    }

    private static (int Open, int Close)? Innermost(List<(int Open, int Close)> ranges, int index)
    {
        (int Open, int Close)? best = null;
        foreach (var r in ranges)
            if (r.Open < index && index <= r.Close && (best is null || r.Open > best.Value.Open)) best = r;
        return best;
    }

    /// <summary>The block is a class/struct/record/interface/enum body (its fields are valid in the whole block).</summary>
    private bool IsTypeBody(int open)
    {
        int start = open - 1;
        while (start >= 0 && _masked[start] is not ';' and not '}' and not '{') start--;
        var header = _masked[(start + 1)..open];
        // Remove what's between parentheses (primary constructor) so parameters aren't confused with the header.
        return System.Text.RegularExpressions.Regex.IsMatch(header, @"\b(class|struct|record|interface|enum|object|trait|impl)\b");
    }

    private int SkipSpace(int i)
    {
        while (i < _masked.Length && char.IsWhiteSpace(_masked[i])) i++;
        return i;
    }

    /// <summary>Skips «where T : …», «: base(…)», return types «-> T» or «: Type» between the «)» and the «{».</summary>
    private int SkipConstraints(int i)
    {
        if (i >= _masked.Length || _masked[i] == '{') return i;
        int k = i, depth = 0;
        while (k < _masked.Length && k - i < 300)
        {
            char c = _masked[k];
            if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (depth == 0 && c == '{') return k;
            else if (depth == 0 && c is ';' or '=' && !(c == '=' && k + 1 < _masked.Length && _masked[k + 1] == '>')) return i;
            k++;
        }
        return i;
    }

    /// <summary>Replaces the content of strings and comments with spaces (keeping positions).</summary>
    private static string Mask(string text)
    {
        var c = text.ToCharArray();
        int i = 0;
        while (i < c.Length)
        {
            if (c[i] == '/' && i + 1 < c.Length && c[i + 1] == '/')
            {
                while (i < c.Length && c[i] != '\n') c[i++] = ' ';
            }
            else if (c[i] == '/' && i + 1 < c.Length && c[i + 1] == '*')
            {
                c[i++] = ' '; c[i++] = ' ';
                while (i < c.Length && !(c[i] == '*' && i + 1 < c.Length && c[i + 1] == '/')) { if (c[i] != '\n') c[i] = ' '; i++; }
                if (i < c.Length) { c[i++] = ' '; if (i < c.Length) c[i++] = ' '; }
            }
            else if (c[i] is '"' or '\'' or '`')
            {
                char q = c[i];
                bool verbatim = q == '"' && i > 0 && c[i - 1] == '@';
                i++;
                while (i < c.Length)
                {
                    if (!verbatim && c[i] == '\\' && i + 1 < c.Length) { c[i++] = ' '; c[i++] = ' '; continue; }
                    if (c[i] == q)
                    {
                        if (verbatim && i + 1 < c.Length && c[i + 1] == q) { c[i++] = ' '; c[i++] = ' '; continue; }
                        i++;
                        break;
                    }
                    if (c[i] == '\n' && q != '`' && !verbatim) break; // unclosed string: it doesn't swallow the rest of the file
                    c[i++] = ' ';
                }
            }
            else i++;
        }
        return new string(c);
    }
}
