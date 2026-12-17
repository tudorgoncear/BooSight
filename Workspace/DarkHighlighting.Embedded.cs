using System.IO;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace Boo.Workspace;

/// <summary>
/// Mixed languages: JSX/TSX (tags inside JavaScript/TypeScript), PHP with HTML (outside &lt;?php ?&gt;
/// is HTML), Laravel's Blade ({{ }}, @if, @foreach…) and Rails' ERB (&lt;% %&gt;). Each part with its
/// language's colours, all with the theme palette.
/// </summary>
public static partial class DarkHighlighting
{
    private const string Ns = "http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008";

    /// <summary>JSX/TSX: JavaScript (with TypeScript) plus «&lt;Button onClick={…}&gt;» tags. «a &lt; b» and «Array&lt;string&gt;» aren't taken as tags.</summary>
    private const string JsxXshd = $$$"""
        <SyntaxDefinition name="JSX" extensions=".jsx;.tsx" xmlns="{{{Ns}}}">
          <Color name="Keywords"/>
          <Color name="MethodCall"/>
          <Color name="String"/>
          <Color name="Comment"/>
          <RuleSet name="Tag">
            <Span color="String"><Begin>"</Begin><End>"</End></Span>
            <Span color="String"><Begin>'</Begin><End>'</End></Span>
            <Span ruleSet="JavaScript/" multiline="true"><Begin color="Keywords">\{</Begin><End color="Keywords">\}</End></Span>
            <Rule color="MethodCall">[\w\-:]+(?=\s*=)</Rule>
            <Rule color="MethodCall">\b[\w\-]+\b</Rule>
          </RuleSet>
          <RuleSet>
            <Span color="Keywords" ruleSet="Tag" multiline="true">
              <Begin>(?&lt;![\w)\].\]]\s*)&lt;/?(?=[A-Za-z&gt;])[\w.:\-]*</Begin>
              <End>/?&gt;</End>
            </Span>
            <Import ruleSet="JavaScript/"/>
          </RuleSet>
        </SyntaxDefinition>
        """;

    /// <summary>PHP with HTML: outside &lt;?php … ?&gt; it's HTML; inside, PHP.</summary>
    private const string PhpHtmlXshd = $$$"""
        <SyntaxDefinition name="PHPHTML" extensions=".php;.phtml" xmlns="{{{Ns}}}">
          <Color name="Preprocessor"/>
          <RuleSet>
            <Span ruleSet="PHP/" multiline="true"><Begin color="Preprocessor">&lt;\?(php|=)?</Begin><End color="Preprocessor">\?&gt;</End></Span>
            <Import ruleSet="HTML/"/>
          </RuleSet>
        </SyntaxDefinition>
        """;

    /// <summary>Blade (Laravel): HTML with {{ }}, {!! !!}, @directives and @php … @endphp.</summary>
    private const string BladeXshd = $$$"""
        <SyntaxDefinition name="Blade" extensions=".blade" xmlns="{{{Ns}}}">
          <Color name="Comment"/>
          <Color name="Keywords"/>
          <Color name="Preprocessor"/>
          <RuleSet>
            <Span color="Comment" multiline="true"><Begin>\{\{--</Begin><End>--\}\}</End></Span>
            <Span ruleSet="PHP/" multiline="true"><Begin color="Preprocessor">\{!!</Begin><End color="Preprocessor">!!\}</End></Span>
            <Span ruleSet="PHP/" multiline="true"><Begin color="Preprocessor">\{\{</Begin><End color="Preprocessor">\}\}</End></Span>
            <Span ruleSet="PHP/" multiline="true"><Begin color="Keywords">@php\b</Begin><End color="Keywords">@endphp\b</End></Span>
            <Span ruleSet="PHP/"><Begin color="Keywords">@(if|elseif|unless|isset|empty|foreach|forelse|for|while|switch|case|auth|guest|can|cannot|env|section|yield|include|includeIf|extends|each|push|prepend|stack|component|slot|props|class|style|method|error|json|selected|checked|disabled|livewire)\b\s*\(</Begin><End>\)(?=\s*$|\s*[^)])</End></Span>
            <Rule color="Keywords">@[A-Za-z]+\b</Rule>
            <Span ruleSet="PHP/" multiline="true"><Begin color="Preprocessor">&lt;\?(php|=)?</Begin><End color="Preprocessor">\?&gt;</End></Span>
            <Import ruleSet="HTML/"/>
          </RuleSet>
        </SyntaxDefinition>
        """;

    /// <summary>ERB (Rails): HTML with &lt;% %&gt; (Ruby), &lt;%= %&gt; and &lt;%# comments %&gt;.</summary>
    private const string ErbXshd = $$$"""
        <SyntaxDefinition name="ERB" extensions=".erb" xmlns="{{{Ns}}}">
          <Color name="Comment"/>
          <Color name="Preprocessor"/>
          <RuleSet>
            <Span color="Comment" multiline="true"><Begin>&lt;%\#</Begin><End>%&gt;</End></Span>
            <Span ruleSet="Ruby/" multiline="true"><Begin color="Preprocessor">&lt;%[=\-]?</Begin><End color="Preprocessor">-?%&gt;</End></Span>
            <Import ruleSet="HTML/"/>
          </RuleSet>
        </SyntaxDefinition>
        """;

    /// <summary>Mixed definitions by extension (resolved once the others are already painted).</summary>
    private static string? EmbeddedXshd(string ext) => ext.ToLowerInvariant() switch
    {
        ".jsx" or ".tsx" => JsxXshd,
        ".php" or ".phtml" => PhpHtmlXshd,
        ".blade" => BladeXshd,
        ".erb" => ErbXshd,
        _ => null,
    };

    private static XshdSyntaxDefinition LoadEmbedded(string xshdText, IReadOnlyDictionary<Role, System.Windows.Media.Color> palette)
    {
        using var reader = XmlReader.Create(new StringReader(xshdText));
        var xshd = HighlightingLoader.LoadXshd(reader);
        foreach (var color in xshd.Elements.OfType<XshdColor>()) Paint(color, palette);
        return xshd;
    }
}
