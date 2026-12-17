using System.IO;
using System.Text.RegularExpressions;

namespace Boo.Workspace;

/// <summary>A property (or field, or enum value) of a type: for the card that shows on hover.</summary>
public sealed record TypeMember(string Type, string Name, string? Summary, int Line, string? From);

/// <summary>A C# type found in the project: where it is and what properties it has (inherited ones too).</summary>
public sealed record TypeCardInfo(string Kind, string Name, string? Base, string Path, int Line, string? Summary, IReadOnlyList<TypeMember> Members);

/// <summary>
/// Knowing a model's properties without a language server (a .razor has none, and in a workspace with several
/// projects the C# one doesn't always see the others'): the classes, records, structs, interfaces and enums of the
/// project folders' .cs and .razor files are read. What's read from each file is kept and only reread if it changes.
/// </summary>
public static class CSharpTypes
{
    private sealed record Decl(string Kind, string Name, int Offset);
    private sealed record FileTypes(DateTime Write, long Length, List<Decl> Decls);

    private static readonly Dictionary<string, FileTypes> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex DeclRx = new(@"\b(class|record\s+struct|record\s+class|record|struct|interface|enum)\s+([A-Za-z_]\w*)", RegexOptions.Compiled);
    private static readonly HashSet<string> Exts = new(StringComparer.OrdinalIgnoreCase) { ".cs", ".razor" };

    /// <summary>Type <paramref name="name"/> (<paramref name="preferPath"/>'s first if there are several), or null.</summary>
    public static TypeCardInfo? Find(IEnumerable<string> roots, string name, string? preferPath = null)
    {
        var hits = Locate(roots, name);
        if (hits.Count == 0) return null;
        // Partial classes: the properties of all their parts are merged.
        var first = hits.OrderByDescending(h => string.Equals(h.Path, preferPath, StringComparison.OrdinalIgnoreCase))
                        .ThenBy(h => h.Kind == "interface" ? 1 : 0).First();
        var info = Read(first.Path, first.Decl);
        if (info is null) return null;
        var members = new List<TypeMember>(info.Members);
        foreach (var other in hits.Where(h => h != first && h.Decl.Kind == first.Decl.Kind))
            if (Read(other.Path, other.Decl) is { } part)
                members.AddRange(part.Members.Where(m => members.All(x => x.Name != m.Name)));
        // Inherited members (up to 4 levels): «from Base».
        var baseName = info.Base;
        var seen = new HashSet<string> { name };
        for (int depth = 0; depth < 4 && baseName is { } b && seen.Add(b); depth++)
        {
            var bh = Locate(roots, b).FirstOrDefault(h => h.Decl.Kind != "interface");
            if (bh.Path is null || Read(bh.Path, bh.Decl) is not { } bi) break;
            members.AddRange(bi.Members.Where(m => members.All(x => x.Name != m.Name)).Select(m => m with { From = m.From ?? b }));
            baseName = bi.Base;
        }
        return info with { Members = members };
    }

    /// <summary>Only where it is (for F12 when the language server doesn't know).</summary>
    public static List<(string Path, int Line)> Where(IEnumerable<string> roots, string name) =>
        [.. Locate(roots, name).Select(h => (h.Path, LineOf(h.Path, h.Decl.Offset)))];

    private static int LineOf(string path, int offset)
    {
        try { var t = File.ReadAllText(path); return t.AsSpan(0, Math.Min(offset, t.Length)).Count('\n'); }
        catch { return 0; }
    }

    private readonly record struct Hit(string Path, Decl Decl)
    {
        public string Kind => Decl.Kind;
    }

    private static List<Hit> Locate(IEnumerable<string> roots, string name)
    {
        var list = new List<Hit>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // workspace folders nested inside one another
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            foreach (var f in ProjectFiles.Enumerate(root))
            {
                if (!Exts.Contains(Path.GetExtension(f)) || !seen.Add(f)) continue;
                foreach (var d in DeclsOf(f))
                    if (d.Name == name) list.Add(new Hit(f, d));
            }
        }
        return list;
    }

    private static List<Decl> DeclsOf(string path)
    {
        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists || fi.Length > 1_500_000) return []; }
        catch { return []; }
        lock (Cache)
            if (Cache.TryGetValue(path, out var c) && c.Write == fi.LastWriteTimeUtc && c.Length == fi.Length) return c.Decls;
        string text;
        try { text = File.ReadAllText(path); } catch { return []; }
        var decls = new List<Decl>();
        foreach (Match m in DeclRx.Matches(text))
        {
            if (InCommentOrString(text, m.Index)) continue;
            var kind = m.Groups[1].Value.StartsWith("record") ? "record" : m.Groups[1].Value;
            decls.Add(new Decl(kind, m.Groups[2].Value, m.Index));
        }
        lock (Cache) Cache[path] = new FileTypes(fi.LastWriteTimeUtc, fi.Length, decls);
        return decls;
    }

    /// <summary>Approximate: is that position inside a line comment or a string on that same line?</summary>
    private static bool InCommentOrString(string text, int at)
    {
        int ls = text.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
        var before = text.AsSpan(ls, at - ls);
        int sl = before.IndexOf("//");
        if (sl >= 0) return true;
        int quotes = 0;
        foreach (var ch in before) if (ch == '"') quotes++;
        return quotes % 2 == 1;
    }

    private static readonly Regex MemberRx = new(
        @"^\s*(?:\[[^\]\n]*\]\s*)*(?<mods>(?:(?:public|internal|protected|private|static|virtual|override|required|new|readonly|abstract|sealed|const|partial|volatile)\s+)*)" +
        @"(?<type>[A-Za-z_][\w.]*(?:\s*<[^;{}()=\n]*>)?(?:\[\s*,*\s*\])*\??)\s+(?<name>[A-Za-z_]\w*)\s*(?<tail>\{\s*(?:(?:public|private|protected|internal|init)\s+)*(?:get|set|init)\b|=>|=(?!=)|;)",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly HashSet<string> NotTypes = ["return", "new", "await", "throw", "else", "case", "yield", "using", "var", "goto", "event", "delegate", "class", "record", "struct", "interface", "enum", "namespace", "operator"];

    private static TypeCardInfo? Read(string path, Decl d)
    {
        string text;
        try { text = File.ReadAllText(path); } catch { return null; }
        if (d.Offset >= text.Length) return null;
        int line = text.AsSpan(0, d.Offset).Count('\n');
        var summary = DocAbove(text, d.Offset);
        int afterName = text.IndexOf(d.Name, d.Offset, StringComparison.Ordinal) + d.Name.Length;
        // The type's own generics: «class X<T>» → skipped.
        int p = SkipSpaces(text, afterName);
        if (p < text.Length && text[p] == '<') p = SkipBalanced(text, p, '<', '>');
        var members = new List<TypeMember>();
        // record with parameters: «record Point(int X, int Y)».
        p = SkipSpaces(text, p);
        if (p < text.Length && text[p] == '(')
        {
            int end = SkipBalanced(text, p, '(', ')');
            foreach (var param in SplitTop(text[(p + 1)..Math.Max(p + 1, end - 1)]))
            {
                var m = Regex.Match(param.Trim(), @"^(?:\[[^\]]*\]\s*)*(?<type>.+?)\s+(?<name>[A-Za-z_]\w*)\s*(?:=.*)?$", RegexOptions.Singleline);
                if (m.Success) members.Add(new TypeMember(Clean(m.Groups["type"].Value), m.Groups["name"].Value, null, line, null));
            }
            p = end;
        }
        // The base: «: Base, ISomething» (up to «{», «where» or «;»).
        string? baseName = null;
        int brace = IndexOfBodyStart(text, p);
        var header = text[p..(brace < 0 ? Math.Min(text.Length, p + 300) : brace)];
        var colon = Regex.Match(header, @"^\s*(?:\([^)]*\))?\s*:\s*(?<b>[A-Za-z_][\w.]*)");
        if (colon.Success)
        {
            var b = colon.Groups["b"].Value;
            b = b[(b.LastIndexOf('.') + 1)..];
            if (!(b.Length > 1 && b[0] == 'I' && char.IsUpper(b[1]))) baseName = b; // interfaces don't carry properties
        }
        if (brace < 0) return new TypeCardInfo(d.Kind, d.Name, baseName, path, line, summary, members);
        int close = SkipBalanced(text, brace, '{', '}');
        var body = text[(brace + 1)..Math.Max(brace + 1, close - 1)];
        int bodyLine = text.AsSpan(0, brace + 1).Count('\n');
        if (d.Kind == "enum")
        {
            foreach (var part in SplitTop(StripComments(body)))
            {
                var m = Regex.Match(part.Trim(), @"^(?:\[[^\]]*\]\s*)*(?<name>[A-Za-z_]\w*)\s*(?:=\s*(?<v>.+))?$", RegexOptions.Singleline);
                if (m.Success) members.Add(new TypeMember(m.Groups["v"].Success ? "= " + m.Groups["v"].Value.Trim() : "", m.Groups["name"].Value, null, bodyLine, null));
            }
            return new TypeCardInfo(d.Kind, d.Name, null, path, line, summary, members);
        }
        // Only what's directly inside the type (not inside methods or nested types).
        var top = StripComments(body);
        var depth = Depths(top);
        foreach (Match m in MemberRx.Matches(top))
        {
            if (depth[m.Groups["name"].Index] != 0) continue; // inside a method or a nested type
            var mods = m.Groups["mods"].Value;
            var type = m.Groups["type"].Value.Trim();
            if (NotTypes.Contains(type) || mods.Contains("private") || mods.Contains("const") && d.Kind != "class") continue;
            var tail = m.Groups["tail"].Value;
            bool isProperty = tail.StartsWith('{') || tail == "=>";
            // Fields: only public ones (in a DTO they sometimes are); otherwise, only properties.
            if (!isProperty && !mods.Contains("public")) continue;
            if (d.Kind == "interface" || mods.Contains("public") || mods.Contains("internal") || mods.Contains("protected") || d.Kind == "record" && isProperty)
            {
                int nameAt = brace + 1 + m.Groups["name"].Index;
                members.Add(new TypeMember(Clean(type), m.Groups["name"].Value, DocAbove(text, nameAt), text.AsSpan(0, nameAt).Count('\n'), null));
            }
        }
        return new TypeCardInfo(d.Kind, d.Name, baseName, path, line, summary, members);
    }

    private static string Clean(string type) => Regex.Replace(type.Trim(), @"\s+", " ").Replace("System.", "").Replace("Collections.Generic.", "");

    /// <summary>At what brace depth each character is (braces inside strings don't count).</summary>
    private static int[] Depths(string s)
    {
        var d = new int[s.Length + 1];
        int depth = 0;
        char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            d[i] = depth;
            if (quote != '\0')
            {
                if (c == '\\' && quote == '"') { i++; if (i < s.Length) d[i] = depth; continue; }
                if (c == quote || c == '\n') quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '{') depth++;
            else if (c == '}') depth = Math.Max(0, depth - 1);
        }
        d[s.Length] = depth;
        return d;
    }

    /// <summary>// and /* */ comments replaced with spaces (same positions and line breaks).</summary>
    private static string StripComments(string s)
    {
        var chars = s.ToCharArray();
        for (int i = 0; i + 1 < chars.Length; i++)
        {
            if (chars[i] == '"') { i++; while (i < chars.Length && chars[i] != '"' && chars[i] != '\n') { if (chars[i] == '\\') i++; i++; } continue; }
            if (chars[i] == '/' && chars[i + 1] == '/') { while (i < chars.Length && chars[i] != '\n') chars[i++] = ' '; continue; }
            if (chars[i] == '/' && chars[i + 1] == '*')
            {
                while (i < chars.Length && !(chars[i] == '*' && i + 1 < chars.Length && chars[i + 1] == '/')) { if (chars[i] != '\n') chars[i] = ' '; i++; }
                if (i + 1 < chars.Length) { chars[i] = ' '; chars[i + 1] = ' '; i++; }
            }
        }
        return new string(chars);
    }

    /// <summary>The text of the «/// &lt;summary&gt;» just above, on one line.</summary>
    private static string? DocAbove(string text, int at)
    {
        int ls = text.LastIndexOf('\n', Math.Max(0, at - 1));
        var lines = new List<string>();
        while (ls > 0)
        {
            int prev = text.LastIndexOf('\n', ls - 1);
            var l = text[(prev + 1)..ls].Trim();
            if (l.StartsWith('[') && l.EndsWith(']')) { ls = prev; continue; } // attributes between the comment and the property
            if (!l.StartsWith("///")) break;
            lines.Insert(0, l[3..].Trim());
            ls = prev;
            if (prev < 0) break;
        }
        if (lines.Count == 0) return null;
        var s = Regex.Replace(string.Join(" ", lines), @"<see\s+cref=""(?:\w:)?([^""]+)""\s*/>", "$1");
        s = Regex.Replace(s, @"<[^>]+>", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length == 0 ? null : s.Length > 160 ? s[..160] + "…" : s;
    }

    private static int SkipSpaces(string t, int i) { while (i < t.Length && char.IsWhiteSpace(t[i])) i++; return i; }

    /// <summary>From an «open» to past its pair.</summary>
    private static int SkipBalanced(string t, int i, char open, char close)
    {
        int depth = 0;
        for (; i < t.Length; i++)
        {
            if (t[i] == open) depth++;
            else if (t[i] == close && --depth == 0) return i + 1;
        }
        return t.Length;
    }

    private static int IndexOfBodyStart(string t, int from)
    {
        for (int i = from; i < t.Length && i < from + 2000; i++)
        {
            if (t[i] == '{') return i;
            if (t[i] == ';') return -1; // «record X(int A);» or «class X;» with no body
        }
        return -1;
    }

    /// <summary>Comma-separated parts that aren't inside &lt;&gt;, () or [].</summary>
    private static IEnumerable<string> SplitTop(string s)
    {
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '<' or '(' or '[') depth++;
            else if (c is '>' or ')' or ']') depth--;
            else if (c == ',' && depth == 0) { if (s[start..i].Trim().Length > 0) yield return s[start..i]; start = i + 1; }
        }
        if (s[start..].Trim().Length > 0) yield return s[start..];
    }

    /// <summary>
    /// The type <paramref name="name"/> is declared with in this text: «Type Name { get; set; }», «Type name =»,
    /// «Type name;», a parameter «(Type name)» or «@inject Type Name». null if not seen.
    /// </summary>
    public static string? DeclaredTypeOf(string text, string name)
    {
        var w = Regex.Escape(name);
        var inject = Regex.Match(text, $@"^\s*@inject\s+(?<type>[\w.<>,\s\[\]?]+?)\s+{w}\s*$", RegexOptions.Multiline);
        if (inject.Success) return inject.Groups["type"].Value.Trim();
        foreach (Match m in Regex.Matches(text, $@"(?<type>[A-Za-z_][\w.]*(?:\s*<[^;{{}}()=\n]*>)?(?:\[\s*,*\s*\])*\??)\s+{w}\s*(?:\{{|=(?!=)|;|,|\)|=>)"))
        {
            var type = m.Groups["type"].Value.Trim();
            if (NotTypes.Contains(type) || type is "in" or "is" or "as" or "out" or "ref" or "params" or "this") continue;
            return type;
        }
        return null;
    }

    /// <summary>What's inside a collection or a Task: «List&lt;Product&gt;?» → «Product». The name without namespace.</summary>
    public static string ElementName(string type)
    {
        var t = type.Trim().TrimEnd('?');
        for (int i = 0; i < 3; i++)
        {
            var g = Regex.Match(t, @"^(?:[\w.]+\.)?(?:List|IList|IEnumerable|ICollection|IReadOnlyList|IReadOnlyCollection|ObservableCollection|HashSet|Task|ValueTask|Nullable|IQueryable|Collection|Lazy)\s*<(?<in>.+)>$");
            if (!g.Success) break;
            t = g.Groups["in"].Value.Trim().TrimEnd('?');
        }
        t = Regex.Replace(t, @"\[\s*,*\s*\]$", "").TrimEnd('?');
        int lt = t.IndexOf('<');
        if (lt > 0) t = t[..lt];
        return t[(t.LastIndexOf('.') + 1)..];
    }
}
