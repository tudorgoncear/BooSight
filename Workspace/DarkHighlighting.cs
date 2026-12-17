using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Xml;
using Boo.Themes;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace Boo.Workspace;

/// <summary>
/// BooSight's syntax colours. AvalonEdit ships definitions (.xshd) for many languages, each with its
/// own palette meant for a white background (blue, maroon, violet…). Here those definitions are loaded and each
/// named colour ("Keywords", "String", "Comment", "MethodCall"…) is mapped to a ROLE in a common palette:
/// keyword, type, string, number/constant, comment, method/name, meta (preprocessor, attributes…).
/// Each role's colours come from the active theme (Syn* keys in Themes/*.xaml), so C#, XAML, JSON,
/// TypeScript, SQL, Python… look consistent and change with the theme.
/// </summary>
public static partial class DarkHighlighting
{
    private enum Role { Keyword, Type, String, Number, Comment, Method, Meta, Plain }

    private static readonly Dictionary<string, IHighlightingDefinition?> Cache = new(StringComparer.OrdinalIgnoreCase);

    // Extensions without their own definition that are close enough to another.
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cshtml"] = ".razor", [".vue"] = ".html", [".svelte"] = ".html", [".astro"] = ".html", [".mdx"] = ".md",
        [".ts"] = ".js", [".mts"] = ".js", [".cts"] = ".js", [".mjs"] = ".js", [".cjs"] = ".js",
        [".csproj"] = ".xml", [".fsproj"] = ".xml", [".vbproj"] = ".xml", [".nuspec"] = ".xml", [".runsettings"] = ".xml", [".props"] = ".xml", [".targets"] = ".xml", [".config"] = ".xml", [".resx"] = ".xml", [".slnx"] = ".xml",
        [".scss"] = ".css", [".less"] = ".css",
    };

    /// <summary>AvalonEdit colour name → role. Anything not here is left in the code text colour.</summary>
    private static readonly Dictionary<string, Role> Roles = new(StringComparer.OrdinalIgnoreCase)
    {
        // Comments and documentation
        [Loc.T("Comment")] = Role.Comment, ["DocComment"] = Role.Comment, ["BlockQuote"] = Role.Comment,
        ["XmlString"] = Role.Comment, ["KnownDocTags"] = Role.Comment, ["XmlPunctuation"] = Role.Comment,
        // Strings
        [Loc.T("String")] = Role.String, [Loc.T("Char")] = Role.String, [Loc.T("Character")] = Role.String, [Loc.T("Regex")] = Role.String,
        ["AttributeValue"] = Role.String, ["CData"] = Role.String, [Loc.T("Value")] = Role.String, ["DateLiteral"] = Role.String,
        ["AddedText"] = Role.String,
        // Numbers and constants
        [Loc.T("Number")] = Role.Number, ["NumberLiteral"] = Role.Number, [Loc.T("Digits")] = Role.Number,
        ["TrueFalse"] = Role.Number, ["NullOrValueKeywords"] = Role.Number, [Loc.T("Bool")] = Role.Number, [Loc.T("Null")] = Role.Number,
        ["BooleanConstants"] = Role.Number, [Loc.T("Literals")] = Role.Number, [Loc.T("Constants")] = Role.Number,
        ["JavaScriptLiterals"] = Role.Number, ["RemovedText"] = Role.Number,
        // Keywords (and markup tags, which play the same role)
        [Loc.T("Keywords")] = Role.Keyword, ["ContextKeywords"] = Role.Keyword, ["GotoKeywords"] = Role.Keyword,
        ["ExceptionKeywords"] = Role.Keyword, ["CheckedKeyword"] = Role.Keyword, ["UnsafeKeywords"] = Role.Keyword,
        ["OperatorKeywords"] = Role.Keyword, ["ParameterModifiers"] = Role.Keyword, ["NamespaceKeywords"] = Role.Keyword,
        ["SemanticKeywords"] = Role.Keyword, [Loc.T("Modifiers")] = Role.Keyword, [Loc.T("Visibility")] = Role.Keyword,
        ["ThisOrBaseReference"] = Role.Keyword, ["GetSetAddRemove"] = Role.Keyword, ["JavaScriptKeyWords"] = Role.Keyword,
        ["CompoundKeywords"] = Role.Keyword, [Loc.T("This")] = Role.Keyword, [Loc.T("Friend")] = Role.Keyword,
        ["LoopKeywords"] = Role.Keyword, ["JumpKeywords"] = Role.Keyword, ["ControlFlow"] = Role.Keyword,
        ["ExceptionHandling"] = Role.Keyword, ["AccessKeywords"] = Role.Keyword, ["AccessModifiers"] = Role.Keyword,
        ["SelectionStatements"] = Role.Keyword, ["IterationStatements"] = Role.Keyword, ["JumpStatements"] = Role.Keyword,
        ["ExceptionHandlingStatements"] = Role.Keyword, ["ControlStatements"] = Role.Keyword, [Loc.T("Package")] = Role.Keyword,
        ["FunctionKeywords"] = Role.Keyword,
        ["XmlTag"] = Role.Keyword, ["HtmlTag"] = Role.Keyword, [Loc.T("Tags")] = Role.Keyword, ["ScriptTag"] = Role.Keyword,
        ["JavaScriptTag"] = Role.Keyword, ["JScriptTag"] = Role.Keyword, ["VBScriptTag"] = Role.Keyword,
        ["UnknownScriptTag"] = Role.Keyword, ["ASPSectionStartEndTags"] = Role.Keyword, [Loc.T("Selector")] = Role.Keyword,
        [Loc.T("Heading")] = Role.Keyword, ["Heading1"] = Role.Keyword, ["Heading2"] = Role.Keyword, ["Heading3"] = Role.Keyword,
        ["Heading4"] = Role.Keyword, ["Heading5"] = Role.Keyword, ["Heading6"] = Role.Keyword, ["FileName"] = Role.Keyword,
        // Types
        ["ValueTypeKeywords"] = Role.Type, ["ReferenceTypeKeywords"] = Role.Type, ["TypeKeywords"] = Role.Type,
        ["ValueTypes"] = Role.Type, ["ReferenceTypes"] = Role.Type, ["OtherTypes"] = Role.Type, ["DataTypes"] = Role.Type,
        [Loc.T("Void")] = Role.Type, [Loc.T("Class")] = Role.Type, [Loc.T("Variable")] = Role.Type,
        // Methods and names (including XML/HTML attributes, CSS properties and JSON keys)
        ["MethodCall"] = Role.Method, ["MethodName"] = Role.Method, ["FunctionCall"] = Role.Method, [Loc.T("Command")] = Role.Method,
        ["JavaScriptIntrinsics"] = Role.Method, ["JavaScriptGlobalFunctions"] = Role.Method,
        ["AttributeName"] = Role.Method, [Loc.T("Attributes")] = Role.Method, ["UnknownAttribute"] = Role.Method,
        [Loc.T("Property")] = Role.Method, ["FieldName"] = Role.Method, [Loc.T("Link")] = Role.Method,
        // Meta: preprocessor, declarations, entities, headers
        [Loc.T("Preprocessor")] = Role.Meta, ["XmlDeclaration"] = Role.Meta, ["DocType"] = Role.Meta, [Loc.T("Entity")] = Role.Meta,
        [Loc.T("Entities")] = Role.Meta, ["EntityReference"] = Role.Meta, ["BrokenEntity"] = Role.Meta, [Loc.T("Namespace")] = Role.Meta,
        ["JavaDocTags"] = Role.Meta, ["CommentTags"] = Role.Meta, [Loc.T("Image")] = Role.Meta, [Loc.T("Header")] = Role.Meta,
        [Loc.T("Position")] = Role.Meta, ["StringInterpolation"] = Role.Meta, [Loc.T("Code")] = Role.Meta,
        // Punctuation and operators: the normal code colour (no colour of their own)
        [Loc.T("Punctuation")] = Role.Plain, [Loc.T("Operators")] = Role.Plain, [Loc.T("Colon")] = Role.Plain, ["CurlyBraces"] = Role.Plain,
        [Loc.T("Slash")] = Role.Plain, [Loc.T("Assignment")] = Role.Plain, ["UnchangedText"] = Role.Plain,
    };

    /// <summary>Language of a Markdown code block («```csharp») → extension with a definition.</summary>
    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["csharp"] = ".cs", ["cs"] = ".cs", ["c#"] = ".cs", ["razor"] = ".razor", ["cshtml"] = ".razor", ["blazor"] = ".razor",
        ["sql"] = ".sql", ["tsql"] = ".sql", ["mssql"] = ".sql",
        ["typescript"] = ".ts", ["ts"] = ".ts", ["tsx"] = ".ts", ["javascript"] = ".js", ["js"] = ".js", ["jsx"] = ".js",
        ["json"] = ".json", ["jsonc"] = ".json", ["xml"] = ".xml", ["xaml"] = ".xml", ["csproj"] = ".xml", ["html"] = ".html",
        ["css"] = ".css", ["scss"] = ".css", ["python"] = ".py", ["py"] = ".py", ["java"] = ".java", ["php"] = ".php",
        ["cpp"] = ".cpp", ["c++"] = ".cpp", ["c"] = ".c", ["powershell"] = ".ps1", ["ps1"] = ".ps1", ["pwsh"] = ".ps1",
        ["markdown"] = ".md", ["md"] = ".md", ["vb"] = ".vb", ["patch"] = ".patch", ["diff"] = ".patch",
        ["rust"] = ".rs", ["rs"] = ".rs", ["go"] = ".go", ["golang"] = ".go", ["kotlin"] = ".kt", ["kt"] = ".kt", ["swift"] = ".swift",
        ["dart"] = ".dart", ["ruby"] = ".rb", ["rb"] = ".rb", ["elixir"] = ".ex", ["ex"] = ".ex", ["fsharp"] = ".fs", ["f#"] = ".fs",
        ["yaml"] = ".yml", ["yml"] = ".yml", ["toml"] = ".toml", ["ini"] = ".ini", ["env"] = ".env", ["dotenv"] = ".env",
        ["bash"] = ".sh", ["sh"] = ".sh", ["shell"] = ".sh", ["zsh"] = ".sh", ["console"] = ".sh", ["dockerfile"] = ".dockerfile", ["docker"] = ".dockerfile",
    };

    /// <summary>Definition for a chat code block by its language («csharp», «sql»…). Null if none.</summary>
    public static IHighlightingDefinition? ForLanguage(string? language)
    {
        var lang = language?.Trim().Split(' ', 2)[0];
        return !string.IsNullOrEmpty(lang) && Languages.TryGetValue(lang, out var ext) ? ForFile("x" + ext) : null;
    }

    /// <summary>
    /// Is it an «ignore» file? .gitignore, .dockerignore, .npmignore, .prettierignore, .eslintignore, .helmignore…
    /// (they all start with a dot and end in «ignore», and share git's pattern format).
    /// </summary>
    public static bool IsIgnoreFile(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith('.') && name.EndsWith("ignore", StringComparison.OrdinalIgnoreCase) && name.Length > ".ignore".Length - 1;
    }

    /// <summary>
    /// Colours for «ignore» files (AvalonEdit ships none): comments, folders (ending in «/»),
    /// wildcards (* ** ?), negations («!» at the start), ranges ([Dd]ebug) and escaped characters.
    /// </summary>
    private static IHighlightingDefinition IgnoreDefinition()
    {
        var p = Palette();
        string Hex(Role r) => $"#{p[r].R:X2}{p[r].G:X2}{p[r].B:X2}";
        var xshd = $"""
            <SyntaxDefinition name="Ignore" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
              <Color name="Comment" foreground="{Hex(Role.Comment)}" fontStyle="italic"/>
              <Color name="Negation" foreground="{Hex(Role.Keyword)}" fontWeight="bold"/>
              <Color name="Folder" foreground="{Hex(Role.Type)}"/>
              <Color name="Wildcard" foreground="{Hex(Role.Number)}" fontWeight="bold"/>
              <Color name="Range" foreground="{Hex(Role.String)}"/>
              <Color name="Escape" foreground="{Hex(Role.Meta)}"/>
              <RuleSet>
                <Span color="Comment" begin="^\s*\#" end="$"/>
                <Rule color="Negation">^\s*!</Rule>
                <Rule color="Escape">\\.</Rule>
                <Rule color="Range">\[[^\]\n]*\]</Rule>
                <Rule color="Wildcard">\*\*|\*|\?</Rule>
                <Rule color="Folder">[^\s/*?\[\]!\\]*/</Rule>
              </RuleSet>
            </SyntaxDefinition>
            """;
        using var reader = XmlReader.Create(new StringReader(xshd));
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }

    /// <summary>Definition for the file with the current theme's colours.</summary>
    public static IHighlightingDefinition? ForFile(string path)
    {
        if (IsIgnoreFile(path))
        {
            var ignoreKey = ThemeManager.Current + "|ignore";
            if (!Cache.TryGetValue(ignoreKey, out var ignore))
            {
                try { ignore = IgnoreDefinition(); }
                catch (Exception ex) when (ex is XmlException or HighlightingDefinitionInvalidException) { ignore = null; }
                Cache[ignoreKey] = ignore;
            }
            return ignore;
        }

        var ext = ExtensionByName(path) ?? Path.GetExtension(path);
        if (Aliases.TryGetValue(ext, out var alias)) ext = alias;
        var key = ThemeManager.Current + "|" + ext;
        if (Cache.TryGetValue(key, out var cached)) return cached;

        IHighlightingDefinition? def = null;
        try
        {
            var all = LoadDefinitions();
            var resolver = new Resolver(all);
            if (ext.Equals(".razor", StringComparison.OrdinalIgnoreCase)) def = resolver.Load(RazorDefinition(Palette()));
            else if (EmbeddedXshd(ext) is { } mixed) def = resolver.Load(LoadEmbedded(mixed, Palette()));
            else
            {
                var xshd = all.FirstOrDefault(d => d.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase));
                if (xshd is not null) def = resolver.Load(xshd);
            }
        }
        catch (Exception ex) when (ex is XmlException or HighlightingDefinitionInvalidException) { def = null; }

        Cache[key] = def;
        return def;
    }

    /// <summary>Loads AvalonEdit's definitions (fresh every time: they get modified) and applies the theme palette.</summary>
    private static List<XshdSyntaxDefinition> LoadDefinitions()
    {
        var palette = Palette();
        var asm = typeof(HighlightingManager).Assembly;
        var list = new List<XshdSyntaxDefinition>();
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.EndsWith(".xshd", StringComparison.OrdinalIgnoreCase)))
        {
            using var stream = asm.GetManifestResourceStream(res);
            if (stream is null) continue;
            using var reader = XmlReader.Create(stream);
            var xshd = HighlightingLoader.LoadXshd(reader);
            foreach (var color in xshd.Elements.OfType<XshdColor>()) Paint(color, palette);
            Patch(xshd, palette);
            list.Add(xshd);
        }
        // The ones AvalonEdit doesn't ship: Rust, Go, Kotlin, Swift, Dart, Ruby, Elixir, F#, YAML, TOML, INI, shell, Dockerfile
        foreach (var xshd in ExtraDefinitions())
        {
            foreach (var color in xshd.Elements.OfType<XshdColor>()) Paint(color, palette);
            list.Add(xshd);
        }
        return list;
    }

    private static void Paint(XshdColor color, IReadOnlyDictionary<Role, Color> palette)
    {
        // Normal weight everywhere: colour already distinguishes; AvalonEdit's bold made the code uneven.
        // Only Markdown headings stay bold.
        bool heading = color.Name?.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) == true;
        color.FontWeight = heading || color.Name is "StrongEmphasis" ? FontWeights.Bold : null;
        if (color.Name is "Emphasis") color.FontStyle = FontStyles.Italic;

        if (color.Name is not null && Roles.TryGetValue(color.Name, out var role))
            // Plain carries the code colour explicitly: inside a colour span (a CSS block's braces)
            // an empty colour would inherit the span's.
            color.Foreground = new SimpleHighlightingBrush(palette[role]);
        else if (color.Foreground is not null)
            color.Foreground = null; // unknown: better the normal code colour than a colour from another palette
    }

    /// <summary>
    /// Fixes to two AvalonEdit definitions: Python's doesn't colour numbers (its rule is missing a «|»)
    /// and JavaScript's (also used for TypeScript) doesn't know `…` templates, async/await
    /// or TypeScript types.
    /// </summary>
    private static void Patch(XshdSyntaxDefinition xshd, IReadOnlyDictionary<Role, Color> palette)
    {
        const string number = @"\b0[xX][0-9a-fA-F]+|(\b\d+(\.[0-9]+)?|\.[0-9]+)([eE][+-]?[0-9]+)?";
        var main = xshd.Elements.OfType<XshdRuleSet>().FirstOrDefault(r => r.Name is null);
        if (main is null) return;

        // Without analysing the code, PascalCase names (WebApplication, List, UserService…) are painted as types:
        // otherwise, in C#, Java, C++ or TypeScript most of a line stays uncoloured. It goes last: a call
        // («CreateBuilder(») is still a method.
        if (xshd.Name is "C#" or "Java" or "C++" or "JavaScript")
        {
            xshd.Elements.Add(new XshdColor { Name = "BooPascalType", Foreground = new SimpleHighlightingBrush(palette[Role.Type]) });
            main.Elements.Add(new XshdRule { Regex = PascalTypeRegex, ColorReference = new XshdReference<XshdColor>(null, "BooPascalType") });
        }

        if (xshd.Name == "Python")
        {
            foreach (var rule in main.Elements.OfType<XshdRule>().Where(r => r.ColorReference.ReferencedElement == "NumberLiteral"))
            {
                rule.Regex = number;
                rule.RegexType = XshdRegexType.Default;
            }
        }
        else if (xshd.Name == "JavaScript")
        {
            XshdReference<XshdColor> Inline(Role role) => new(new XshdColor { Foreground = new SimpleHighlightingBrush(palette[role]) });
            var keywords = new XshdKeywords { ColorReference = Inline(Role.Keyword) };
            foreach (var w in new[] { "async", "await", "of", "let", "type", "interface", "implements", "readonly", "declare", "namespace",
                                      "module", "enum", "keyof", "as", "satisfies", "abstract", "public", "private", "protected", "static",
                                      "get", "set", "from", "import", "export", "extends", "class", "constructor", "yield" })
                keywords.Words.Add(w);
            var types = new XshdKeywords { ColorReference = Inline(Role.Type) };
            foreach (var w in new[] { "string", "number", "boolean", "any", "unknown", "never", "void", "object", "bigint", "symbol",
                                      Loc.T("Promise"), Loc.T("Record"), Loc.T("Partial"), Loc.T("Readonly"), Loc.T("Array"), Loc.T("Map"), Loc.T("Set") })
                types.Words.Add(w);
            var template = new XshdSpan
            {
                BeginRegex = "`", EndRegex = "`", Multiline = true,
                SpanColorReference = new XshdReference<XshdColor>(null, Loc.T("String")),
            };
            main.Elements.Insert(0, template);
            main.Elements.Insert(0, types);
            main.Elements.Insert(0, keywords);
            // TypeScript decorators (Angular, NestJS): @Component, @Injectable(), @Input…
            main.Elements.Add(new XshdRule { Regex = @"@[A-Za-z_][\w.]*", ColorReference = Inline(Role.Meta) });
        }
    }

    private static Dictionary<Role, Color> Palette()
    {
        Color C(string key, Color fallback) => Application.Current?.TryFindResource(key) is Color c ? c : fallback;
        return new()
        {
            [Role.Keyword] = C("SynKeyword", Color.FromRgb(0xFF, 0x8F, 0x70)),
            [Role.Type] = C("SynType", Color.FromRgb(0x5E, 0xD2, 0xE3)),
            [Role.String] = C("SynString", Color.FromRgb(0xA3, 0xDE, 0x87)),
            [Role.Number] = C("SynNumber", Color.FromRgb(0xFF, 0x94, 0xBE)),
            [Role.Comment] = C("SynComment", Color.FromRgb(0x7D, 0x8C, 0xA6)),
            [Role.Method] = C("SynMethod", Color.FromRgb(0x8D, 0xB8, 0xFF)),
            [Role.Meta] = C("SynMeta", Color.FromRgb(0xD9, 0xBC, 0x85)),
            [Role.Plain] = Application.Current?.TryFindResource("CodeInk") is SolidColorBrush ink ? ink.Color : Color.FromRgb(0xE6, 0xE6, 0xE6),
        };
    }
}
