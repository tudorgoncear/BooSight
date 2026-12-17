using System.IO;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace Boo.Workspace;

/// <summary>
/// Razor (Blazor .razor and .cshtml): HTML with HTML colours and the C# with C# colours: the @code { },
/// @{ }, @( ) blocks, the directives (@page, @using, @inject…), @if/@foreach with their condition and expressions (@counter,
/// @item.Name). References between definitions are also resolved here (HTML uses JavaScript's and CSS's)
/// with the theme-painted versions, not AvalonEdit's ones with their white-background colours.
/// </summary>
public static partial class DarkHighlighting
{
    private const string RazorXshd = """
        <SyntaxDefinition name="Razor" extensions=".razor;.cshtml" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
          <Color name="Comment"/>
          <Color name="Keywords"/>
          <Color name="Preprocessor"/>
          <Color name="MethodCall"/>
          <RuleSet>
            <Span color="Comment" multiline="true"><Begin>@\*</Begin><End>\*@</End></Span>
            <Span multiline="true" ruleSet="C#/"><Begin color="Keywords">@(code|functions)\b\s*\{</Begin><End color="Keywords">^\}</End></Span>
            <Span multiline="true" ruleSet="C#/"><Begin color="Keywords">@\{</Begin><End color="Keywords">^\s*\}\s*$</End></Span>
            <Span ruleSet="C#/"><Begin color="Keywords">@\(</Begin><End color="Keywords">\)</End></Span>
            <Span ruleSet="C#/"><Begin color="Keywords">^\s*@(page|using|inject|inherits|layout|implements|attribute|namespace|typeparam|rendermode|preservewhitespace|model|addTagHelper|removeTagHelper)\b</Begin><End>$</End></Span>
            <Span ruleSet="C#/"><Begin color="Keywords">@(if|else\s+if|foreach|for|while|switch|lock)\b</Begin><End>(?=\{)|$</End></Span>
            <Rule color="Keywords">@(else|do|try|catch|finally|await)\b</Rule>
            <Rule color="Keywords">\}\s*else\b</Rule>
            <Rule color="Preprocessor">@@</Rule>
            <Rule color="Preprocessor">@[A-Za-z_][\w.]*</Rule>
            <Import ruleSet="HTML/"/>
          </RuleSet>
        </SyntaxDefinition>
        """;

    private static XshdSyntaxDefinition RazorDefinition(IReadOnlyDictionary<Role, System.Windows.Media.Color> palette)
    {
        using var reader = XmlReader.Create(new StringReader(RazorXshd));
        var xshd = HighlightingLoader.LoadXshd(reader);
        foreach (var color in xshd.Elements.OfType<XshdColor>()) Paint(color, palette);
        return xshd;
    }

    /// <summary>The «C#/», «HTML/», «JavaScript/»… references point to our already painted definitions.</summary>
    private sealed class Resolver(List<XshdSyntaxDefinition> definitions) : IHighlightingDefinitionReferenceResolver
    {
        private readonly Dictionary<string, IHighlightingDefinition> _loaded = new(StringComparer.OrdinalIgnoreCase);

        public IHighlightingDefinition GetDefinition(string name)
        {
            if (_loaded.TryGetValue(name, out var done)) return done;
            var xshd = definitions.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            return xshd is null ? HighlightingManager.Instance.GetDefinition(name) : Load(xshd);
        }

        public IHighlightingDefinition Load(XshdSyntaxDefinition xshd)
        {
            var def = HighlightingLoader.Load(xshd, this);
            if (xshd.Name is not null) _loaded[xshd.Name] = def;
            return def;
        }
    }
}
