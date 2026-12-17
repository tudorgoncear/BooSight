using System.Text.RegularExpressions;

namespace Boo.Workspace.Completion;

/// <summary>
/// Variables declared in the open file (fields, parameters, local variables…) and which ones can be used
/// where the cursor is: if you type «log» inside a block where «logger» exists, it shows; outside it, it doesn't.
/// It isn't a compiler: they're declaration patterns per language family and scopes by { } braces.
/// (With the language server installed, its suggestions replace these: it knows exactly what's in scope.)
/// </summary>
public static partial class DocumentSymbols
{
    public sealed record Result(IReadOnlyList<string> Visible, IReadOnlySet<string> Hidden);

    private static readonly HashSet<string> BraceFamilies =
        ["csharp", "java", "kotlin", "swift", "c", "js", "php", "go", "rust", "razor"];

    /// <summary>Variables visible at <paramref name="caret"/> and those declared in the file that aren't.</summary>
    public static Result At(string text, LanguageInfo lang, int caret)
    {
        var decls = Declarations(text, lang);
        if (!BraceFamilies.Contains(lang.Family))
            return new Result(decls.Select(d => d.Name).Distinct(StringComparer.Ordinal).ToList(), new HashSet<string>());

        var scope = new Scope(text);
        var visible = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, index) in decls)
        {
            declared.Add(name);
            if (index < caret && caret <= index + name.Length) continue; // it's the very word being typed
            if (scope.IsVisible(index, name.Length, caret) && seen.Add(name)) visible.Add(name);
        }
        declared.ExceptWith(visible);
        return new Result(visible, declared);
    }

    private static List<(string Name, int Index)> Declarations(string text, LanguageInfo lang)
    {
        var found = new List<(string, int)>();
        void Add(MatchCollection ms)
        {
            foreach (Match m in ms)
            {
                var g = m.Groups["n"];
                if (g.Success && g.Value.Length >= 2 && !lang.Keywords.Contains(g.Value) && g.Value is not "this" and not "self")
                    found.Add((g.Value, g.Index));
            }
        }

        switch (lang.Family)
        {
            case "csharp" or "java" or "kotlin" or "swift" or "c":
                Add(VarLike().Matches(text));
                Add(TypedDeclaration().Matches(text));   // ILogger<X> _logger;  string name = …;  (ILogger<X> logger, int id)
                Add(ForeachVar().Matches(text));
                Add(LambdaParam().Matches(text));        // context => …   (a, b) => …
                break;
            case "js" or "php" or "razor":
                Add(VarLike().Matches(text));
                Add(TypedDeclaration().Matches(text));
                Add(TsParam().Matches(text));            // (logger: Logger, id)
                Add(PhpVar().Matches(text));
                Add(ForeachVar().Matches(text));
                Add(LambdaParam().Matches(text));
                break;
            case "python":
                Add(PyAssign().Matches(text));
                foreach (Match m in PyDefParams().Matches(text))
                    foreach (var p in m.Groups["p"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var n = p.Split('=', ':')[0].Trim().TrimStart('*');
                        if (n.Length >= 2 && n is not "self" and not "cls") found.Add((n, m.Index));
                    }
                Add(PyFor().Matches(text));
                break;
            case "go":
                Add(GoShort().Matches(text));
                Add(VarLike().Matches(text));
                Add(TsParam().Matches(text));
                break;
            case "rust":
                Add(RustLet().Matches(text));
                Add(TsParam().Matches(text));
                break;
            default:
                Add(VarLike().Matches(text));
                break;
        }
        return found;
    }

    // var x / let x / const x / val x / auto x / dim x
    [GeneratedRegex(@"\b(?:var|let|const|val|auto|dim)\s+(?<n>[A-Za-z_$][\w$]*)")]
    private static partial Regex VarLike();

    // Type (with generics, nullables, arrays) + lowercase or «_» name + (= ; , ) )
    [GeneratedRegex(@"\b[A-Za-z_][\w.]*(?:<[^<>;()]*(?:<[^<>;()]*>)?[^<>;()]*>)?(?:\[\])?\??\s+(?<n>_?[a-z_][\w]*)\s*(?=[=;,)])")]
    private static partial Regex TypedDeclaration();

    [GeneratedRegex(@"\b(?:foreach|for)\s*\(\s*(?:var|let|const|[\w<>\[\]?.]+)\s+(?<n>[A-Za-z_$][\w$]*)\s+(?:in|of)\b")]
    private static partial Regex ForeachVar();

    // x => …   and (a, b) => … (parentheses are already covered by TypedDeclaration/TsParam when they carry a type)
    [GeneratedRegex(@"(?:(?<=[(,=]\s*)|(?<=\basync\s+)|(?<=\(\s*[^()]*,\s*))(?<n>[a-z_$][\w$]*)\s*(?=\)?\s*=>)")]
    private static partial Regex LambdaParam();

    [GeneratedRegex(@"[(,]\s*(?<n>[A-Za-z_$][\w$]*)\??\s*:\s*[\w<>\[\]|.&]+")]
    private static partial Regex TsParam();

    [GeneratedRegex(@"(?<n>\$[A-Za-z_]\w*)")]
    private static partial Regex PhpVar();

    [GeneratedRegex(@"^[ \t]*(?:self\.)?(?<n>[A-Za-z_]\w*)\s*(?::\s*[\w\[\], .|]+)?\s*=(?!=)", RegexOptions.Multiline)]
    private static partial Regex PyAssign();

    [GeneratedRegex(@"\bdef\s+\w+\s*\((?<p>[^)]*)\)")]
    private static partial Regex PyDefParams();

    [GeneratedRegex(@"\bfor\s+(?<n>[A-Za-z_]\w*)\s+in\b")]
    private static partial Regex PyFor();

    [GeneratedRegex(@"\b(?<n>[A-Za-z_]\w*)\s*:=")]
    private static partial Regex GoShort();

    [GeneratedRegex(@"\blet\s+(?:mut\s+)?(?<n>[A-Za-z_]\w*)")]
    private static partial Regex RustLet();
}
