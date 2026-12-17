using System.IO;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace Boo.Workspace;

/// <summary>
/// Languages AvalonEdit doesn't ship (Rust, Go, Kotlin, Swift, Dart, Ruby, Elixir, F#, YAML, TOML, INI, shell,
/// Dockerfile). Written here with the same colour names as AvalonEdit's definitions, so they go through
/// the same theme palette as the rest.
/// </summary>
public static partial class DarkHighlighting
{
    private sealed record LangDef(string Name, string Extensions)
    {
        public string? Line { get; init; }
        public string? BlockBegin { get; init; }
        public string? BlockEnd { get; init; }
        public string[] Keywords { get; init; } = [];
        public string[] Types { get; init; } = [];
        public string[] Constants { get; init; } = [];
        /// <summary>Strings: start, end, whether they can span several lines and whether «\» escapes.</summary>
        public (string Begin, string End, bool Multi, bool Escapes)[] Strings { get; init; } = [];
        /// <summary>Own rules (colour, regex), before the keywords.</summary>
        public (string Color, string Regex)[] Rules { get; init; } = [];
        public bool CaseInsensitive { get; init; }
        /// <summary>Colour «Name(» as a call and «PascalName» as a type.</summary>
        public bool Code { get; init; } = true;
    }

    private const string NumberRegex = @"\b0[xX][0-9a-fA-F_]+|\b0[bB][01_]+|\b\d[\d_]*(\.\d[\d_]*)?([eE][+-]?\d+)?";
    /// <summary>PascalCase names (with some lowercase: CONSTANTS don't count), which are almost always types.</summary>
    private const string PascalTypeRegex = @"\b[A-Z][A-Za-z0-9_]*[a-z][A-Za-z0-9_]*\b";
    private const string CallRegex = @"\b[A-Za-z_][A-Za-z0-9_]*(?=\s*\()";

    private static readonly (string Begin, string End, bool Multi, bool Escapes) Dq = ("\"", "\"", false, true), Sq = ("'", "'", false, true);

    private static IEnumerable<LangDef> ExtraLanguages() =>
    [
        new("Rust", ".rs")
        {
            Line = "//", BlockBegin = "/*", BlockEnd = "*/",
            Strings = [("r#\"", "\"#", true, false), ("\"", "\"", true, true)],
            Rules = [("Preprocessor", @"\#!?\[[^\]]*\]"), ("MethodCall", @"\b[a-z_][A-Za-z0-9_]*!"), ("String", @"'(\\.|[^'\\])'"), ("Preprocessor", @"'[a-z_]\w*\b")],
            Keywords = ["as", "async", "await", "break", "const", "continue", "crate", "dyn", "else", "enum", "extern", "fn", "for", "if", "impl", "in",
                        "let", "loop", "match", "mod", "move", "mut", "pub", "ref", "return", "self", "Self", "static", "struct", "super", "trait",
                        "type", "unsafe", "use", "where", "while", "yield"],
            Types = ["i8", "i16", "i32", "i64", "i128", "isize", "u8", "u16", "u32", "u64", "u128", "usize", "f32", "f64", "bool", "char", "str"],
            Constants = ["true", "false", "None", "Some", "Ok", "Err"],
        },
        new("Go", ".go")
        {
            Line = "//", BlockBegin = "/*", BlockEnd = "*/",
            Strings = [Dq, ("`", "`", true, false), Sq],
            Keywords = ["break", "case", "chan", "const", "continue", "default", "defer", "else", "fallthrough", "for", "func", "go", "goto", "if",
                        "import", "interface", "map", "package", "range", "return", "select", "struct", "switch", "type", "var"],
            Types = ["bool", "byte", "complex64", "complex128", "error", "float32", "float64", "int", "int8", "int16", "int32", "int64", "rune",
                     "string", "uint", "uint8", "uint16", "uint32", "uint64", "uintptr", "any"],
            Constants = ["true", "false", "nil", "iota"],
        },
        new("Kotlin", ".kt;.kts")
        {
            Line = "//", BlockBegin = "/*", BlockEnd = "*/",
            Strings = [("\"\"\"", "\"\"\"", true, false), Dq, Sq],
            Rules = [("Preprocessor", @"@[A-Za-z_]\w*"), ("Preprocessor", @"\$\{?\w+\}?")],
            Keywords = ["package", "import", "class", "interface", "fun", "val", "var", "if", "else", "when", "for", "while", "do", "return", "break",
                        "continue", "object", "companion", "data", "sealed", "enum", "open", "override", "private", "public", "protected", "internal",
                        "abstract", "final", "lateinit", "by", "in", "is", "as", "typealias", "try", "catch", "finally", "throw", "this", "super",
                        "suspend", "inline", "reified", "operator", "init", "constructor", "where", "out", "vararg", "const", "value"],
            Constants = ["true", "false", "null"],
        },
        new("Swift", ".swift")
        {
            Line = "//", BlockBegin = "/*", BlockEnd = "*/",
            Strings = [("\"\"\"", "\"\"\"", true, true), Dq],
            Rules = [("Preprocessor", @"@[A-Za-z_]\w*"), ("Preprocessor", @"\#[A-Za-z_]\w*")],
            Keywords = ["import", "class", "struct", "enum", "protocol", "extension", "func", "var", "let", "if", "else", "guard", "switch", "case",
                        "default", "for", "in", "while", "repeat", "return", "break", "continue", "throw", "throws", "rethrows", "try", "catch", "do",
                        "defer", "init", "deinit", "self", "Self", "super", "static", "public", "private", "fileprivate", "internal", "open", "final",
                        "override", "mutating", "lazy", "weak", "unowned", "inout", "where", "as", "is", "async", "await", "actor", "some", "any",
                        "typealias", "subscript", "associatedtype", "get", "set"],
            Constants = ["true", "false", "nil"],
        },
        new("Dart", ".dart")
        {
            Line = "//", BlockBegin = "/*", BlockEnd = "*/",
            Strings = [("'''", "'''", true, true), ("\"\"\"", "\"\"\"", true, true), Dq, Sq],
            Rules = [("Preprocessor", @"@[A-Za-z_]\w*")],
            Keywords = ["abstract", "as", "assert", "async", "await", "break", "case", "catch", "class", "const", "continue", "covariant", "default",
                        "deferred", "do", "else", "enum", "export", "extends", "extension", "external", "factory", "final", "finally", "for", "get",
                        "if", "implements", "import", "in", "is", "late", "library", "mixin", "new", "on", "operator", "part", "required", "rethrow",
                        "return", "set", "show", "static", "super", "switch", "sync", "this", "throw", "try", "typedef", "var", "while", "with", "yield"],
            Types = ["int", "double", "num", "bool", "void", "dynamic"],
            Constants = ["true", "false", "null"],
        },
        new("Ruby", ".rb;.rake;.gemspec;.ru")
        {
            Line = "#", BlockBegin = "^=begin", BlockEnd = "^=end",
            Strings = [Dq, Sq],
            Rules = [("TrueFalse", @"(?<![:\w]):[A-Za-z_]\w*[?!]?"), ("Preprocessor", @"@{1,2}[A-Za-z_]\w*"), ("Preprocessor", @"\$[A-Za-z_]\w*")],
            Keywords = ["BEGIN", "END", "alias", "and", "begin", "break", "case", "class", "def", "defined?", "do", "else", "elsif", "end", "ensure",
                        "for", "if", "in", "module", "next", "not", "or", "redo", "rescue", "retry", "return", "self", "super", "then", "undef",
                        "unless", "until", "when", "while", "yield", "require", "require_relative", "attr_accessor", "attr_reader", "attr_writer",
                        "private", "protected", "public", "include", "extend", "raise", "lambda", "proc"],
            Constants = ["true", "false", "nil"],
        },
        new("Elixir", ".ex;.exs")
        {
            Line = "#",
            Strings = [("\"\"\"", "\"\"\"", true, true), Dq, Sq],
            Rules = [("TrueFalse", @"(?<![:\w]):[A-Za-z_]\w*[?!]?"), ("Preprocessor", @"@[A-Za-z_]\w*"), ("TrueFalse", @"\b[a-z_]\w*:(?=\s)")],
            Keywords = ["def", "defp", "defmodule", "defmacro", "defmacrop", "defstruct", "defimpl", "defprotocol", "defguard", "defdelegate", "do",
                        "end", "fn", "case", "cond", "if", "else", "unless", "with", "for", "receive", "try", "catch", "rescue", "after", "raise",
                        "import", "alias", "require", "use", "quote", "unquote", "when", "and", "or", "not", "in"],
            Constants = ["true", "false", "nil"],
        },
        new("F#", ".fs;.fsx;.fsi")
        {
            Line = "//", BlockBegin = @"\(\*", BlockEnd = @"\*\)",
            Strings = [("\"\"\"", "\"\"\"", true, false), Dq],
            Rules = [("Preprocessor", @"\[<[^>]*>\]")],
            Keywords = ["let", "mutable", "rec", "fun", "function", "match", "with", "if", "then", "else", "elif", "for", "to", "downto", "do", "done",
                        "while", "yield", "return", "use", "open", "module", "namespace", "type", "of", "and", "or", "not", "member", "override",
                        "static", "abstract", "default", "interface", "inherit", "new", "begin", "end", "in", "as", "lazy", "try", "finally", "raise",
                        "private", "public", "internal", "async", "task", "val", "struct", "class", "exception", "inline", "when"],
            Types = ["int", "int64", "float", "decimal", "string", "bool", "char", "unit", "byte", "obj", "list", "option", "seq", "array"],
            Constants = ["true", "false", "null", "None", "Some", "Ok", "Error"],
        },
        new("YAML", ".yml;.yaml")
        {
            Line = "#", Code = false,
            Strings = [Dq, ("'", "'", false, false)],
            Rules = [("Preprocessor", @"^---|^\.\.\."), ("Preprocessor", @"[&*][A-Za-z0-9_-]+"), ("Property", @"[A-Za-z0-9_.\-/$]+(?=\s*:(\s|$))"),
                     ("Preprocessor", @"![A-Za-z!]+")],
            Constants = ["true", "false", "null", "yes", "no", "on", "off", "True", "False", "Null", "~"],
        },
        new("TOML", ".toml")
        {
            Line = "#", Code = false,
            Strings = [("\"\"\"", "\"\"\"", true, true), ("'''", "'''", true, false), Dq, ("'", "'", false, false)],
            Rules = [("Keywords", @"^\s*\[\[?[^\]]*\]\]?"), ("Property", @"^\s*[A-Za-z0-9_.\-""']+(?=\s*=)")],
            Constants = ["true", "false"],
        },
        new("INI", ".ini;.cfg;.conf;.properties;.env;.editorconfig")
        {
            Line = "[#;]", Code = false,
            Strings = [Dq],
            Rules = [("Keywords", @"^\s*\[[^\]]*\]"), ("Property", @"^\s*(export\s+)?[A-Za-z0-9_.\-]+(?=\s*[=:])")],
            Constants = ["true", "false", "yes", "no", "on", "off"],
        },
        new("Shell", ".sh;.bash;.zsh")
        {
            Line = @"(?<![\$\w])\#", Code = false,
            Strings = [Dq, ("'", "'", false, false)],
            Rules = [("Preprocessor", @"\$\{[^}]*\}|\$[A-Za-z_]\w*|\$[0-9#@?*$!-]"), ("MethodCall", @"^\s*[A-Za-z_][\w-]*(?=\s*\(\)\s*\{)")],
            Keywords = ["if", "then", "else", "elif", "fi", "for", "while", "until", "do", "done", "case", "esac", "function", "in", "return",
                        "export", "local", "readonly", "echo", "set", "unset", "source", "exit", "shift", "cd", "test", "read", "printf", "trap"],
            Constants = ["true", "false"],
        },
        new("Dockerfile", ".dockerfile")
        {
            Line = "#", Code = false, CaseInsensitive = true,
            Strings = [Dq, ("'", "'", false, false)],
            Rules = [("Keywords", @"^\s*(FROM|RUN|CMD|LABEL|MAINTAINER|EXPOSE|ENV|ADD|COPY|ENTRYPOINT|VOLUME|USER|WORKDIR|ARG|ONBUILD|STOPSIGNAL|HEALTHCHECK|SHELL)\b"),
                     ("Keywords", @"\bAS\b"), ("Preprocessor", @"\$\{[^}]*\}|\$[A-Za-z_]\w*"), ("Property", @"--[a-z-]+(?==)")],
        },
    ];

    /// <summary>The <see cref="ExtraLanguages"/> definitions in .xshd format, to load them like AvalonEdit's.</summary>
    private static IEnumerable<XshdSyntaxDefinition> ExtraDefinitions()
    {
        foreach (var lang in ExtraLanguages())
        {
            XshdSyntaxDefinition? def = null;
            try
            {
                using var reader = XmlReader.Create(new StringReader(ToXshd(lang)));
                def = HighlightingLoader.LoadXshd(reader);
            }
            catch (Exception ex) when (ex is XmlException or ICSharpCode.AvalonEdit.Highlighting.HighlightingDefinitionInvalidException) { }
            if (def is not null) yield return def;
        }
    }

    private static string ToXshd(LangDef l)
    {
        static string X(string s) => SecurityElement.Escape(s);
        var sb = new StringBuilder();
        sb.Append($"""<SyntaxDefinition name="{X(l.Name)}" extensions="{X(l.Extensions)}" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">""");
        foreach (var c in new[] { "Comment", "String", "NumberLiteral", "Keywords", "TypeKeywords", "TrueFalse", "MethodCall", "Preprocessor", "Property" })
            sb.Append($"""<Color name="{c}"/>""");
        sb.Append($"""<RuleSet ignoreCase="{(l.CaseInsensitive ? "true" : "false")}">""");
        if (l.BlockBegin is not null)
            sb.Append($"""<Span color="Comment" multiline="true"><Begin>{X(Literal(l.BlockBegin))}</Begin><End>{X(Literal(l.BlockEnd!))}</End></Span>""");
        if (l.Line is not null)
            sb.Append($"""<Span color="Comment"><Begin>{X(Literal(l.Line))}</Begin></Span>""");
        foreach (var (b, e, multi, esc) in l.Strings)
        {
            sb.Append($"""<Span color="String" multiline="{(multi ? "true" : "false")}"><Begin>{X(Literal(b))}</Begin><End>{X(Literal(e))}</End>""");
            if (esc) sb.Append("""<RuleSet><Span begin="\\" end="."/></RuleSet>""");
            sb.Append("</Span>");
        }
        foreach (var (color, regex) in l.Rules) sb.Append($"""<Rule color="{color}">{X(regex)}</Rule>""");
        void Words(string color, string[] words)
        {
            if (words.Length == 0) return;
            // Words with symbols («defined?», «~»): as a rule, because AvalonEdit's Keywords only accept words.
            var plain = words.Where(w => Regex.IsMatch(w, @"^\w+$")).ToArray();
            if (plain.Length > 0)
            {
                sb.Append($"""<Keywords color="{color}">""");
                foreach (var w in plain) sb.Append($"<Word>{X(w)}</Word>");
                sb.Append("</Keywords>");
            }
            foreach (var w in words.Except(plain)) sb.Append($"""<Rule color="{color}">{X(Regex.Escape(w))}</Rule>""");
        }
        Words("Keywords", l.Keywords);
        Words("TypeKeywords", l.Types);
        Words("TrueFalse", l.Constants);
        sb.Append($"""<Rule color="NumberLiteral">{X(NumberRegex)}</Rule>""");
        if (l.Code)
        {
            sb.Append($"""<Rule color="MethodCall">{X(CallRegex)}</Rule>""");
            sb.Append($"""<Rule color="TypeKeywords">{X(PascalTypeRegex)}</Rule>""");
        }
        sb.Append("</RuleSet></SyntaxDefinition>");
        return sb.ToString();
    }

    /// <summary>Delimiters are written as is («/*», «"""»), except those that are already regex (containing «\», «^», «[» or «(?»).</summary>
    private static string Literal(string s) =>
        s.Contains('\\') || s.StartsWith('^') || s.StartsWith('[') || s.StartsWith("(?") ? s : Regex.Escape(s);

    /// <summary>Files known by name rather than by extension.</summary>
    private static string? ExtensionByName(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Containerfile", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".dockerfile", StringComparison.OrdinalIgnoreCase)) return ".dockerfile";
        if (name is "Gemfile" or "Rakefile" or "Podfile" or "Fastfile" or "Vagrantfile") return ".rb";
        if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) return ".env";
        if (name.EndsWith(".blade.php", StringComparison.OrdinalIgnoreCase)) return ".blade";
        if (name is ".bashrc" or ".zshrc" or ".profile" or ".bash_profile") return ".sh";
        return null;
    }
}
