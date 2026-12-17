using System.Text;
using System.Text.RegularExpressions;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Snippets;

namespace Boo.Workspace.Completion;

/// <summary>A snippet: type the prefix («for», «ctor», «rfc»…) and Tab turns it into code.</summary>
public sealed record CodeSnippet(string Prefix, string Title, string Body);

/// <summary>
/// Snippets per language and Emmet for HTML. In the body, «${1:name}» is a placeholder with its default text (Tab
/// jumps to the next; if the number repeats, it's typed in all of them at once), «$0» is where the cursor ends, «\t» an
/// indent and «\n» a new line with the indentation of the line where it was written.
/// </summary>
public static partial class Snippets
{
    private static CodeSnippet S(string p, string t, string b) => new(p, t, b);

    private static readonly CodeSnippet[] CSharp =
    [
        S("prop", Loc.T("property"), "public ${1:string} ${2:Name} { get; set; }$0"),
        S("propr", Loc.T("required property"), "public required ${1:string} ${2:Name} { get; init; }$0"),
        S("ctor", "constructor", "public ${1:ClassName}(${2})\n{\n\t$0\n}"),
        S("class", Loc.T("class"), "public class ${1:Name}\n{\n\t$0\n}"),
        S("interface", Loc.T("interface"), "public interface I${1:Name}\n{\n\t$0\n}"),
        S("record", "record", "public record ${1:Name}(${2:string Value});$0"),
        S("enum", "enum", "public enum ${1:Name}\n{\n\t${2:One},\n\t${3:Two},\n}$0"),
        S("met", Loc.T("method"), "public ${1:void} ${2:DoSomething}(${3})\n{\n\t$0\n}"),
        S("ameth", Loc.T("async method"), "public async Task${1:} ${2:DoSomethingAsync}(${3})\n{\n\t$0\n}"),
        S("if", "if", "if (${1:condition})\n{\n\t$0\n}"),
        S("else", "else", "else\n{\n\t$0\n}"),
        S("for", "for", "for (int ${1:i} = 0; ${1:i} < ${2:length}; ${1:i}++)\n{\n\t$0\n}"),
        S("foreach", "foreach", "foreach (var ${1:item} in ${2:list})\n{\n\t$0\n}"),
        S("while", "while", "while (${1:condition})\n{\n\t$0\n}"),
        S("try", "try / catch", "try\n{\n\t$0\n}\ncatch (${1:Exception} ${2:ex})\n{\n\t\n}"),
        S("tryf", "try / finally", "try\n{\n\t$0\n}\nfinally\n{\n\t\n}"),
        S("switch", "switch", "switch (${1:value})\n{\n\tcase ${2:1}:\n\t\t$0\n\t\tbreak;\n\tdefault:\n\t\tbreak;\n}"),
        S("using", "using", "using (${1:var resource = new Resource()})\n{\n\t$0\n}"),
        S("lock", "lock", "lock (${1:_lock})\n{\n\t$0\n}"),
        S("cw", "Console.WriteLine", "Console.WriteLine(${1:\"\"});$0"),
        S("fact", "test xUnit", "[Fact]\npublic void ${1:Does_what_is_expected}()\n{\n\t$0\n}"),
        S("test", "test NUnit/MSTest", "[Test]\npublic void ${1:Does_what_is_expected}()\n{\n\t$0\n}"),
        S("ex", Loc.T("custom exception"), "public class ${1:My}Exception(string message) : Exception(message);$0"),
    ];

    private static readonly CodeSnippet[] Razor =
    [
        S("page", "@page", "@page \"/${1:route}\"$0"),
        S("code", "@code", "@code {\n\t$0\n}"),
        S("if", "@if", "@if (${1:condition})\n{\n\t$0\n}"),
        S("foreach", "@foreach", "@foreach (var ${1:item} in ${2:list})\n{\n\t$0\n}"),
        S("param", "[Parameter]", "[Parameter] public ${1:string} ${2:Name} { get; set; }$0"),
        S("inject", "@inject", "@inject ${1:NavigationManager} ${2:Nav}$0"),
        S("oninit", "OnInitializedAsync", "protected override async Task OnInitializedAsync()\n{\n\t$0\n}"),
        S("form", "EditForm", "<EditForm Model=\"${1:model}\" OnValidSubmit=\"${2:Save}\">\n\t<DataAnnotationsValidator />\n\t$0\n\t<button type=\"submit\">Save</button>\n</EditForm>"),
    ];

    private static readonly CodeSnippet[] Js =
    [
        S("log", "console.log", "console.log(${1});$0"),
        S("clg", "console.log", "console.log(${1});$0"),
        S("fn", Loc.T("function"), "function ${1:name}(${2}) {\n\t$0\n}"),
        S("afn", Loc.T("arrow function"), "const ${1:name} = (${2}) => {\n\t$0\n};"),
        S("asf", Loc.T("async function"), "async function ${1:name}(${2}) {\n\t$0\n}"),
        S("if", "if", "if (${1:condition}) {\n\t$0\n}"),
        S("ife", "if / else", "if (${1:condition}) {\n\t$0\n} else {\n\t\n}"),
        S("for", "for", "for (let ${1:i} = 0; ${1:i} < ${2:list}.length; ${1:i}++) {\n\t$0\n}"),
        S("forof", "for…of", "for (const ${1:item} of ${2:list}) {\n\t$0\n}"),
        S("forin", "for…in", "for (const ${1:key} in ${2:object}) {\n\t$0\n}"),
        S("try", "try / catch", "try {\n\t$0\n} catch (${1:error}) {\n\t\n}"),
        S("imp", "import", "import { ${2} } from '${1:module}';$0"),
        S("impd", Loc.T("default import"), "import ${2:name} from '${1:module}';$0"),
        S("class", Loc.T("class"), "class ${1:Name} {\n\tconstructor(${2}) {\n\t\t$0\n\t}\n}"),
        S("fetch", "fetch JSON", "const ${1:response} = await fetch(${2:url});\nconst ${3:data} = await ${1:response}.json();$0"),
        S("timeout", "setTimeout", "setTimeout(() => {\n\t$0\n}, ${1:1000});"),
        S("desc", "test describe", "describe('${1:what}', () => {\n\tit('${2:does something}', () => {\n\t\t$0\n\t});\n});"),
    ];

    private static readonly CodeSnippet[] React =
    [
        S("rfc", Loc.T("React component"), "export default function ${1:Component}() {\n\treturn (\n\t\t<div>$0</div>\n\t);\n}"),
        S("us", "useState", "const [${1:value}, set${2:Value}] = useState(${3});$0"),
        S("ue", "useEffect", "useEffect(() => {\n\t$0\n}, [${1}]);"),
        S("um", "useMemo", "const ${1:value} = useMemo(() => ${2}, [${3}]);$0"),
        S("uc", "useCallback", "const ${1:callback} = useCallback((${2}) => {\n\t$0\n}, [${3}]);"),
        S("ur", "useRef", "const ${1:ref} = useRef(${2:null});$0"),
    ];

    private static readonly CodeSnippet[] Python =
    [
        S("def", Loc.T("function"), "def ${1:name}(${2}):\n\t${0:pass}"),
        S("adef", Loc.T("async function"), "async def ${1:name}(${2}):\n\t${0:pass}"),
        S("class", Loc.T("class"), "class ${1:Name}:\n\tdef __init__(self${2}):\n\t\t${0:pass}"),
        S("if", "if", "if ${1:condition}:\n\t${0:pass}"),
        S("for", "for", "for ${1:item} in ${2:list}:\n\t${0:pass}"),
        S("while", "while", "while ${1:condition}:\n\t${0:pass}"),
        S("try", "try / except", "try:\n\t${0:pass}\nexcept ${1:Exception} as ${2:e}:\n\tpass"),
        S("with", "with", "with ${1:open(\"file\")} as ${2:f}:\n\t${0:pass}"),
        S("main", "if __name__", "if __name__ == \"__main__\":\n\t${0:main()}"),
        S("pr", "print", "print(${1})$0"),
        S("dc", "dataclass", "@dataclass\nclass ${1:Name}:\n\t${2:field}: ${3:str}$0"),
        S("test", "test pytest", "def test_${1:something}():\n\t${0:assert True}"),
    ];

    private static readonly CodeSnippet[] Go =
    [
        S("func", Loc.T("function"), "func ${1:name}(${2}) ${3}{\n\t$0\n}"),
        S("iferr", "if err != nil", "if err != nil {\n\treturn ${1:err}\n}$0"),
        S("for", "for", "for ${1:i} := 0; ${1:i} < ${2:n}; ${1:i}++ {\n\t$0\n}"),
        S("forr", "for range", "for ${1:_}, ${2:v} := range ${3:list} {\n\t$0\n}"),
        S("struct", "struct", "type ${1:Name} struct {\n\t$0\n}"),
        S("main", "func main", "func main() {\n\t$0\n}"),
        S("pf", "fmt.Printf", "fmt.Printf(\"${1:%v}\\n\", ${2})$0"),
        S("test", "test", "func Test${1:Something}(t *testing.T) {\n\t$0\n}"),
    ];

    private static readonly CodeSnippet[] Rust =
    [
        S("fn", Loc.T("function"), "fn ${1:name}(${2}) {\n\t$0\n}"),
        S("pfn", Loc.T("public function"), "pub fn ${1:name}(${2}) {\n\t$0\n}"),
        S("struct", "struct", "#[derive(Debug, Clone)]\npub struct ${1:Name} {\n\t$0\n}"),
        S("impl", "impl", "impl ${1:Name} {\n\t$0\n}"),
        S("match", "match", "match ${1:value} {\n\t${2:_} => $0,\n}"),
        S("test", "test", "#[test]\nfn ${1:does_something}() {\n\t$0\n}"),
        S("pl", "println!", "println!(\"${1:{}}\", ${2});$0"),
    ];

    private static readonly CodeSnippet[] Java =
    [
        S("sout", "System.out.println", "System.out.println(${1});$0"),
        S("main", "main", "public static void main(String[] args) {\n\t$0\n}"),
        S("class", Loc.T("class"), "public class ${1:Name} {\n\t$0\n}"),
        S("for", "for", "for (int ${1:i} = 0; ${1:i} < ${2:n}; ${1:i}++) {\n\t$0\n}"),
        S("fore", "for each", "for (${1:var} ${2:item} : ${3:list}) {\n\t$0\n}"),
        S("try", "try / catch", "try {\n\t$0\n} catch (${1:Exception} ${2:e}) {\n\t\n}"),
    ];

    private static readonly CodeSnippet[] Kotlin =
    [
        S("fun", Loc.T("function"), "fun ${1:name}(${2}) {\n\t$0\n}"),
        S("main", "main", "fun main() {\n\t$0\n}"),
        S("dc", "data class", "data class ${1:Name}(val ${2:value}: ${3:String})$0"),
        S("pl", "println", "println(${1})$0"),
    ];

    private static readonly CodeSnippet[] Php =
    [
        S("fn", Loc.T("function"), "function ${1:name}(${2}) {\n\t$0\n}"),
        S("class", Loc.T("class"), "class ${1:Name}\n{\n\t$0\n}"),
        S("foreach", "foreach", "foreach (${1:\\$list} as ${2:\\$item}) {\n\t$0\n}"),
        S("pubf", Loc.T("public method"), "public function ${1:name}(${2})\n{\n\t$0\n}"),
    ];

    private static readonly CodeSnippet[] Dart =
    [
        S("stless", "StatelessWidget", "class ${1:MyWidget} extends StatelessWidget {\n\tconst ${1:MyWidget}({super.key});\n\n\t@override\n\tWidget build(BuildContext context) {\n\t\treturn ${0:const Placeholder()};\n\t}\n}"),
        S("stful", "StatefulWidget", "class ${1:MyWidget} extends StatefulWidget {\n\tconst ${1:MyWidget}({super.key});\n\n\t@override\n\tState<${1:MyWidget}> createState() => _${1:MyWidget}State();\n}\n\nclass _${1:MyWidget}State extends State<${1:MyWidget}> {\n\t@override\n\tWidget build(BuildContext context) {\n\t\treturn ${0:const Placeholder()};\n\t}\n}"),
        S("main", "main", "void main() {\n\t$0\n}"),
    ];

    private static readonly CodeSnippet[] Vue =
    [
        S("vbase", Loc.T("Vue component"), "<script setup lang=\"ts\">\n$0\n</script>\n\n<template>\n\t<div></div>\n</template>\n\n<style scoped>\n</style>"),
        S("ref", "ref", "const ${1:value} = ref(${2});$0"),
        S("computed", "computed", "const ${1:value} = computed(() => ${2});$0"),
    ];

    private static readonly CodeSnippet[] Shell =
    [
        S("if", "if", "if [ ${1:condition} ]; then\n\t$0\nfi"),
        S("for", "for", "for ${1:f} in ${2:*}; do\n\t$0\ndone"),
        S("fn", Loc.T("function"), "${1:name}() {\n\t$0\n}"),
    ];

    private static readonly CodeSnippet[] PowerShell =
    [
        S("fn", Loc.T("function"), "function ${1:Name} {\n\tparam(${2})\n\t$0\n}"),
        S("if", "if", "if (${1:\\$condition}) {\n\t$0\n}"),
        S("foreach", "foreach", "foreach (${1:\\$item} in ${2:\\$list}) {\n\t$0\n}"),
        S("try", "try / catch", "try {\n\t$0\n}\ncatch {\n\tWrite-Error \\$_\n}"),
    ];

    /// <summary>The snippets for a language (by its LSP id).</summary>
    public static IReadOnlyList<CodeSnippet> For(LanguageInfo? lang) => lang?.Id switch
    {
        "csharp" => CSharp,
        "razor" => [.. Razor, .. CSharp.Where(s => s.Prefix is "prop" or "met" or "ameth" or "for" or "try" or "cw")],
        "typescript" or "javascript" => Js,
        "typescriptreact" or "javascriptreact" => [.. React, .. Js],
        "vue" => [.. Vue, .. Js],
        "svelte" or "astro" => Js,
        "python" => Python,
        "go" => Go,
        "rust" => Rust,
        "java" => Java,
        "kotlin" => Kotlin,
        "php" => Php,
        "dart" => Dart,
        "shellscript" => Shell,
        "powershell" => PowerShell,
        _ => [],
    };

    // ───────────── Insert ─────────────

    /// <summary>Replaces the prefix (which ends at the cursor) with the snippet, with its placeholders to jump through with Tab.</summary>
    public static void Insert(TextArea area, CodeSnippet snippet, int prefixStart) =>
        InsertBody(area, snippet.Body, prefixStart, area.Caret.Offset - prefixStart);

    public static void InsertBody(TextArea area, string body, int start, int length)
    {
        // AvalonEdit sets each new line's indentation and the «\t» on insert (with the line's and the file's indentation).
        var doc = area.Document;
        // If another snippet was half done (with its placeholders active), it's finished before starting this one.
        while (!area.StackedInputHandlers.IsEmpty) area.PopStackedInputHandler(area.StackedInputHandlers.Peek());

        var snippet = new Snippet();
        var fields = new Dictionary<int, SnippetReplaceableTextElement>();
        int pos = 0;
        foreach (Match m in Placeholder().Matches(body))
        {
            if (m.Index > pos) snippet.Elements.Add(new SnippetTextElement { Text = Unescape(body[pos..m.Index]) });
            pos = m.Index + m.Length;
            int n = int.Parse(m.Groups["n"].Success ? m.Groups["n"].Value : m.Groups["m"].Value);
            var text = m.Groups["d"].Success ? m.Groups["d"].Value : "";
            if (n == 0)
            {
                if (text.Length > 0) snippet.Elements.Add(new SnippetReplaceableTextElement { Text = text });
                snippet.Elements.Add(new SnippetCaretElement());
            }
            else if (fields.TryGetValue(n, out var first)) snippet.Elements.Add(new SnippetBoundElement { TargetElement = first });
            else
            {
                var el = new SnippetReplaceableTextElement { Text = text };
                fields[n] = el;
                snippet.Elements.Add(el);
            }
        }
        if (pos < body.Length) snippet.Elements.Add(new SnippetTextElement { Text = Unescape(body[pos..]) });

        doc.BeginUpdate();
        try
        {
            doc.Remove(start, length);
            area.Caret.Offset = start;
            snippet.Insert(area);
        }
        finally { doc.EndUpdate(); }
    }

    private static string Unescape(string s) => s.Replace("\\$", "$");

    [GeneratedRegex(@"\$\{(?<n>\d+)(:(?<d>[^}]*))?\}|\$(?<m>\d+)")]
    private static partial Regex Placeholder();

    // ───────────── Emmet (HTML) ─────────────

    /// <summary>The abbreviation ending at the cursor: from the last space (not counting those inside {text}) or the last tag.</summary>
    public static string EmmetCandidate(string lineBeforeCaret)
    {
        int depth = 0, i = lineBeforeCaret.Length;
        while (i > 0)
        {
            char c = lineBeforeCaret[i - 1];
            if (c == '}') depth++;
            else if (c == '{') depth--;
            else if (depth == 0 && (char.IsWhiteSpace(c) || c is '(' or '"' or '\'' or '`')) break;
            i--;
        }
        var cand = lineBeforeCaret[i..];
        // «<div>ul>li»: what comes after the tag already there
        int lt = cand.LastIndexOf('<');
        if (lt >= 0) { int gt = cand.IndexOf('>', lt); cand = gt >= 0 ? cand[(gt + 1)..] : ""; }
        return cand;
    }

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
        { "br", "hr", "img", "input", "meta", "link", "area", "base", "col", "embed", "source", "track", "wbr" };

    private static readonly HashSet<string> HtmlTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "article", "aside", "audio", "b", "blockquote", "body", "br", "button", "canvas", "caption", "code", "dd", "details",
        "dialog", "div", "dl", "dt", "em", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "head",
        "header", "hr", "html", "i", "iframe", "img", "input", "label", "legend", "li", "link", "main", "meta", "nav", "ol", "option", "p",
        "pre", "section", "select", "small", "span", "strong", "sub", "summary", "sup", "table", "tbody", "td", "textarea", "tfoot", "th",
        "thead", "title", "tr", "u", "ul", "video", "svg", "template", "slot",
    };

    /// <summary>
    /// Basic Emmet: «div.box», «ul>li*3», «nav#menu>a.link*4{Home}», «section>h2+p», «!» (whole HTML page).
    /// Returns the body as a snippet (with $1, $2… in the placeholders), or null if it isn't an abbreviation.
    /// </summary>
    public static string? Emmet(string abbr, bool jsx)
    {
        if (abbr == "!")
            return "<!DOCTYPE html>\n<html lang=\"es\">\n<head>\n\t<meta charset=\"UTF-8\">\n\t<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\">\n\t<title>${1:Documento}</title>\n</head>\n<body>\n\t$0\n</body>\n</html>";
        if (!EmmetShape().IsMatch(abbr)) return null;
        // A loose word only if it's an HTML tag (or an uppercase component in JSX): otherwise it's normal text.
        if (!abbr.Any(c => c is '.' or '#' or '>' or '+' or '*' or '{'))
            if (!HtmlTags.Contains(abbr) && !(jsx && char.IsUpper(abbr[0]))) return null;
        int field = 0;
        try
        {
            var sb = new StringBuilder();
            Build(abbr, 0, sb, ref field, jsx, 1);
            var result = sb.ToString().TrimEnd('\n');
            return result.Contains('$') ? result : result + "$0";
        }
        catch { return null; } // abreviatura mal formada
    }

    /// <summary>«a>b+c»: siblings separated by «+», each with its children after «>».</summary>
    private static void Build(string abbr, int depth, StringBuilder sb, ref int field, bool jsx, int parentIndex)
    {
        foreach (var sibling in SplitTop(abbr, '+'))
        {
            int gt = IndexTop(sibling, '>');
            var head = gt < 0 ? sibling : sibling[..gt];
            var children = gt < 0 ? null : sibling[(gt + 1)..];
            var m = Element().Match(head);
            if (!m.Success || m.Length != head.Length) throw new FormatException(head);
            var tag = m.Groups["tag"].Success && m.Groups["tag"].Value.Length > 0 ? m.Groups["tag"].Value : "div";
            var id = m.Groups["id"].Success ? m.Groups["id"].Value : null;
            var classes = m.Groups["cls"].Captures.Select(c => c.Value).ToList();
            var text = m.Groups["text"].Success ? m.Groups["text"].Value : null;
            int times = m.Groups["times"].Success ? int.Parse(m.Groups["times"].Value) : 1;
            var pad = new string('\t', depth);
            for (int i = 1; i <= Math.Min(times, 100); i++)
            {
                sb.Append(pad).Append('<').Append(tag);
                if (id is not null) sb.Append(" id=\"").Append(id).Append('"');
                if (classes.Count > 0) sb.Append(jsx ? " className=\"" : " class=\"").Append(string.Join(' ', classes)).Append('"');
                if (tag is "a") sb.Append(" href=\"${").Append(++field).Append("}\"");
                if (tag is "img") sb.Append(" src=\"${").Append(++field).Append("}\" alt=\"${").Append(++field).Append("}\"");
                if (tag is "input") sb.Append(" type=\"${").Append(++field).Append(":text}\"");
                if (VoidTags.Contains(tag)) { sb.Append(jsx ? " />" : ">").Append('\n'); continue; }
                sb.Append('>');
                int number = times > 1 ? i : parentIndex; // «$»: the number of the nearest repetition
                var inner = text?.Replace("$", number.ToString());
                if (children is not null)
                {
                    sb.Append('\n');
                    if (inner is not null) sb.Append(pad).Append('\t').Append(inner).Append('\n');
                    Build(children, depth + 1, sb, ref field, jsx, times > 1 ? i : parentIndex);
                    sb.Append(pad);
                }
                else sb.Append(inner ?? "${" + ++field + "}");
                sb.Append("</").Append(tag).Append(">\n");
            }
        }
    }

    private static IEnumerable<string> SplitTop(string s, char sep)
    {
        int depth = 0, start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}') depth--;
            else if (s[i] == sep && depth == 0)
            {
                // «+» after «>»: «a>b+c» → b and c are children of a. Respected: only split at the top level (before the first «>»).
                if (sep == '+' && IndexTop(s[..i], '>') >= 0) continue;
                yield return s[start..i];
                start = i + 1;
            }
        }
        yield return s[start..];
    }

    private static int IndexTop(string s, char c)
    {
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}') depth--;
            else if (s[i] == c && depth == 0) return i;
        }
        return -1;
    }

    [GeneratedRegex(@"^([A-Za-z][\w\-]*|[.#][\w\-]+)([.#][\w\-]+)*(\{[^}]*\}|\*\d+)*([>+]([A-Za-z][\w\-]*|[.#][\w\-]+)([.#][\w\-]+)*(\{[^}]*\}|\*\d+)*)*$")]
    private static partial Regex EmmetShape();

    [GeneratedRegex(@"(?<tag>[A-Za-z][\w\-]*)?(#(?<id>[\w\-]+)|\.(?<cls>[\w\-]+))*(\{(?<text>[^}]*)\})?(\*(?<times>\d+))?(\{(?<text>[^}]*)\})?")]
    private static partial Regex Element();
}
