using System.IO;

namespace Boo.Workspace.Completion;

/// <summary>A language: its id (the same LSP uses), name, extensions and keywords for basic autocompletion.</summary>
public sealed record LanguageInfo(string Id, string Name, string[] Extensions, string[] Keywords)
{
    /// <summary>Languages that share the project name index (TS and JS mix, C and C++ too…).</summary>
    public string Family => Id switch
    {
        "typescript" or "typescriptreact" or "javascript" or "javascriptreact" or "vue" or "svelte" or "astro" => "js",
        "c" or "cpp" => "c",
        "razor" => "csharp", // a .razor uses the names from the project's .cs files (and vice versa)
        "css" or "scss" or "less" => "css",
        _ => Id,
    };
}

public static class Languages
{
    private static string[] K(string words) => words.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static readonly string[] JsCommon = K(
        "async await break case catch class const continue debugger default delete do else export extends false finally for " +
        "from function if import in instanceof let new null of return static super switch this throw true try typeof undefined " +
        "var void while yield console document window Promise Array Object String Number Boolean Map Set JSON Math Date Error " +
        "fetch setTimeout setInterval clearTimeout addEventListener querySelector length push map filter reduce forEach find");

    public static readonly IReadOnlyList<LanguageInfo> All =
    [
        new("csharp", "C#", [".cs", ".csx"], K(
            "abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do " +
            "double else enum event explicit extern false finally fixed float for foreach get goto if implicit in init int interface " +
            "internal is lock long namespace new null object operator out override params private protected public readonly record " +
            "ref required return sbyte sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint " +
            "ulong unchecked unsafe ushort using var virtual void volatile when where while with yield nameof value global partial " +
            "Task List Dictionary IEnumerable Console Exception ArgumentNullException CancellationToken ToString Equals GetHashCode")),
        new("typescript", "TypeScript", [".ts", ".mts", ".cts"], [.. JsCommon, .. K(
            "type interface enum implements private protected public readonly abstract declare namespace module keyof infer never " +
            "unknown any string number boolean as satisfies Record Partial Required Readonly Pick Omit")]),
        new("typescriptreact", "TypeScript React", [".tsx"], [.. JsCommon, .. K(
            "type interface enum readonly keyof any string number boolean React useState useEffect useMemo useCallback useRef props children")]),
        new("javascript", "JavaScript", [".js", ".mjs", ".cjs"], JsCommon),
        new("javascriptreact", "JavaScript React", [".jsx"], [.. JsCommon, .. K("React useState useEffect useMemo useCallback useRef props children")]),
        new("python", "Python", [".py", ".pyw"], K(
            "False None True and as assert async await break class continue def del elif else except finally for from global if " +
            "import in is lambda nonlocal not or pass raise return try while with yield self cls print len range enumerate zip " +
            "list dict set tuple str int float bool isinstance super open dataclass property staticmethod classmethod Exception")),
        new("java", "Java", [".java"], K(
            "abstract assert boolean break byte case catch char class const continue default do double else enum extends final " +
            "finally float for if implements import instanceof int interface long native new package private protected public " +
            "return short static strictfp super switch synchronized this throw throws transient try void volatile while var record " +
            "null true false String System out println List ArrayList Map HashMap Override")),
        new("go", "Go", [".go"], K(
            "break case chan const continue default defer else fallthrough for func go goto if import interface map package range " +
            "return select struct switch type var nil true false string int int64 float64 bool byte rune error make new len cap " +
            "append copy delete panic recover fmt Println Printf Errorf context")),
        new("rust", "Rust", [".rs"], K(
            "as async await break const continue crate dyn else enum extern false fn for if impl in let loop match mod move mut pub " +
            "ref return self Self static struct super trait true type unsafe use where while Option Some None Result Ok Err Vec " +
            "String Box Rc Arc HashMap println format unwrap expect clone iter collect")),
        new("c", "C", [".c", ".h"], K(
            "auto break case char const continue default do double else enum extern float for goto if inline int long register " +
            "restrict return short signed sizeof static struct switch typedef union unsigned void volatile while NULL include " +
            "define ifdef ifndef endif printf malloc free sizeof memcpy strlen")),
        new("cpp", "C++", [".cpp", ".cc", ".cxx", ".hpp", ".hh", ".hxx"], K(
            "alignas auto bool break case catch char class const constexpr continue decltype default delete do double else enum " +
            "explicit export extern false float for friend if inline int long mutable namespace new noexcept nullptr operator " +
            "override private protected public return short signed sizeof static struct switch template this throw true try " +
            "typedef typename union unsigned using virtual void volatile while std vector string map unique_ptr shared_ptr cout endl")),
        new("php", "PHP", [".php"], K(
            "abstract and array as break callable case catch class clone const continue declare default do echo else elseif empty " +
            "enddeclare endfor endforeach endif endswitch endwhile extends final finally fn for foreach function global if " +
            "implements include instanceof insteadof interface isset list match namespace new or print private protected public " +
            "readonly require return static switch throw trait try unset use var while yield null true false this self parent")),
        new("ruby", "Ruby", [".rb"], K(
            "alias and begin break case class def defined do else elsif end ensure false for if in module next nil not or redo " +
            "rescue retry return self super then true undef unless until when while yield puts require attr_accessor each map")),
        new("kotlin", "Kotlin", [".kt", ".kts"], K(
            "as break class continue do else false for fun if in interface is null object package return super this throw true try " +
            "typealias val var when while data sealed override private public internal open suspend lateinit companion")),
        new("swift", "Swift", [".swift"], K(
            "associatedtype class deinit enum extension fileprivate func import init inout internal let open operator private " +
            "protocol public static struct subscript typealias var break case continue default defer do else fallthrough for " +
            "guard if in repeat return switch where while as catch false is nil self Self super throw throws true try async await")),
        new("sql", "SQL", [".sql"], K(
            "SELECT FROM WHERE AND OR NOT INSERT INTO VALUES UPDATE SET DELETE CREATE TABLE ALTER DROP INDEX VIEW JOIN INNER LEFT " +
            "RIGHT FULL OUTER ON GROUP BY ORDER HAVING DISTINCT TOP LIMIT AS IN IS NULL LIKE BETWEEN EXISTS UNION ALL CASE WHEN " +
            "THEN ELSE END BEGIN COMMIT ROLLBACK TRANSACTION PRIMARY KEY FOREIGN REFERENCES DEFAULT COUNT SUM AVG MIN MAX " +
            "CAST CONVERT COALESCE ISNULL GETDATE NVARCHAR VARCHAR INT BIGINT DECIMAL DATETIME2 BIT DECLARE EXEC PROCEDURE")),
        new("html", "HTML", [".html", ".htm"], K(
            "html head body div span a href img src alt class id style script link meta title header footer main section article " +
            "nav aside button input form label select option textarea table thead tbody tr td th ul ol li p h1 h2 h3 h4 strong em")),
        new("css", "CSS", [".css"], K(
            "display flex grid block inline none position relative absolute fixed sticky top left right bottom margin padding " +
            "border width height color background font-size font-weight line-height align-items justify-content gap transition " +
            "transform opacity z-index overflow hidden auto cursor pointer box-shadow border-radius var calc important")),
        new("scss", "SCSS", [".scss"], K("@mixin @include @extend @use @forward @if @else @each @for @function @return $ display flex grid")),
        new("less", "Less", [".less"], K("display flex grid margin padding color background")),
        new("json", "JSON", [".json", ".jsonc"], K("true false null")),
        new("yaml", "YAML", [".yml", ".yaml"], K("true false null")),
        new("vue", "Vue", [".vue"], [.. JsCommon, .. K(
            "template script style setup defineProps defineEmits defineExpose defineModel withDefaults ref reactive computed watch " +
            "watchEffect onMounted onUnmounted onBeforeMount nextTick provide inject v-if v-else v-else-if v-for v-show v-model v-bind " +
            "v-on v-slot v-html :key :class :style @click @input @submit.prevent emit props slot RouterLink RouterView useRoute useRouter")]),
        new("svelte", "Svelte", [".svelte"], [.. JsCommon, .. K(
            "script style $state $derived $effect $props $bindable {#if} {:else} {/if} {#each} {/each} {#await} {:then} {/await} " +
            "{@html} onclick bind:value bind:this on:click export onMount onDestroy tick createEventDispatcher writable readable derived")]),
        new("astro", "Astro", [".astro"], [.. JsCommon, .. K(
            "Astro.props Astro.params Astro.request Astro.url Astro.redirect getStaticPaths client:load client:idle client:visible " +
            "client:only set:html slot Fragment import frontmatter")]),
        new("vb", "Visual Basic", [".vb"], K(
            "AddHandler AndAlso As Async Await Boolean ByRef Byte ByVal Case Catch Class Const Continue Date Decimal Dim Do Double Each " +
            "Else ElseIf End Enum Event Exit False Finally For Friend Function Get Handles If Implements Imports In Inherits Integer " +
            "Interface Is IsNot Let Long Loop Me Module MustInherit MustOverride MyBase Namespace New Next Not Nothing NotInheritable " +
            "Object Of Optional Or OrElse Overloads Overridable Overrides ParamArray Partial Private Property Protected Public RaiseEvent " +
            "ReadOnly Return Select Set Shadows Shared Short Single Static String Structure Sub Then Throw To True Try TypeOf Using " +
            "While With WithEvents WriteOnly Yield Console WriteLine List Dictionary Task Exception")),
        new("fsharp", "F#", [".fs", ".fsx", ".fsi"], K(
            "abstract and as async base begin class default do done downto elif else end exception false finally for fun function " +
            "if in inherit inline interface internal lazy let match member module mutable namespace new not null of open or override " +
            "private public rec return static struct then to true try type use val when while with yield task printfn sprintf " +
            "List Seq Array Map Set Option Some None Result Ok Error string int float bool unit")),
        new("dart", "Dart", [".dart"], K(
            "abstract as assert async await break case catch class const continue default do dynamic else enum export extends " +
            "extension factory false final finally for get if implements import in is late library mixin new null on part required " +
            "rethrow return set static super switch this throw true try typedef var void while with yield int double num bool String " +
            "List Map Set Future Stream Widget StatelessWidget StatefulWidget BuildContext build setState")),
        new("elixir", "Elixir", [".ex", ".exs"], K(
            "def defp defmodule defmacro defstruct defimpl defprotocol do end fn case cond if else unless with for receive try " +
            "catch rescue after raise import alias require use when and or not in true false nil Enum Map List String IO GenServer")),
        // .NET projects (MSBuild): their most used tags and properties
        new("msbuild", "MSBuild", [".csproj", ".fsproj", ".vbproj", ".props", ".targets", ".slnx"], K(
            "Project Sdk PropertyGroup ItemGroup PackageReference ProjectReference Reference Include Version Condition Compile None " +
            "Content EmbeddedResource TargetFramework TargetFrameworks OutputType Exe WinExe Library Nullable enable disable " +
            "ImplicitUsings LangVersion RootNamespace AssemblyName UseWPF UseWindowsForms UseMaui TreatWarningsAsErrors " +
            "GenerateDocumentationFile InternalsVisibleTo CopyToOutputDirectory PreserveNewest Always PublishSingleFile " +
            "SelfContained RuntimeIdentifier InvariantGlobalization Microsoft.NET.Sdk Microsoft.NET.Sdk.Web Microsoft.NET.Sdk.Worker " +
            "Microsoft.NET.Sdk.Razor Microsoft.NET.Sdk.BlazorWebAssembly net8.0 net9.0 net10.0 net10.0-windows")),
        new("xml", "XML / XAML", [".xml", ".xaml", ".config", ".resx"], K(
            "Grid StackPanel DockPanel Border TextBlock TextBox Button ListBox ItemsControl DataTemplate Style Setter Trigger Binding " +
            "StaticResource DynamicResource Margin Padding HorizontalAlignment VerticalAlignment Visibility Foreground Background")),
        new("razor", "Razor", [".razor", ".cshtml"], K(
            "@page @using @inject @code @if @else @foreach @for @while @switch @bind @onclick @attribute @layout @inherits " +
            "EventCallback Parameter CascadingParameter StateHasChanged OnInitializedAsync OnParametersSetAsync RenderFragment " +
            "@implements @typeparam @rendermode @onclick @oninput @onchange @onsubmit @onkeydown @bind-Value @bind:event @bind:after " +
            "@key @ref @attributes @preservewhitespace InteractiveServer InteractiveWebAssembly InteractiveAuto " +
            "OnInitialized OnParametersSet OnAfterRender OnAfterRenderAsync ShouldRender InvokeAsync SetParametersAsync " +
            "NavigationManager NavigateTo IJSRuntime InvokeVoidAsync InvokeAsync HttpClient GetFromJsonAsync PostAsJsonAsync " +
            "Inject SupplyParameterFromForm SupplyParameterFromQuery EditorRequired StreamRendering PersistentComponentState " +
            "PageTitle HeadContent HeadOutlet Router RouteView FocusOnNavigate NavLink NavLinkMatch LayoutView LayoutComponentBase " +
            "ComponentBase IDisposable IAsyncDisposable ChildContent Body AuthorizeView Authorized NotAuthorized CascadingAuthenticationState " +
            "EditForm EditContext Model OnValidSubmit OnInvalidSubmit DataAnnotationsValidator ValidationSummary ValidationMessage " +
            "InputText InputTextArea InputNumber InputSelect InputCheckbox InputDate InputRadio InputRadioGroup InputFile " +
            "Virtualize ErrorBoundary DynamicComponent QuickGrid PropertyColumn TemplateColumn " +
            "abstract async await bool break case catch class const continue decimal default do double else enum false finally " +
            "float for foreach if int interface is new null object override private protected public readonly record return " +
            "static string switch this throw true try var void while List Task Dictionary IEnumerable")),
        new("powershell", "PowerShell", [".ps1", ".psm1"], K(
            "function param begin process end if elseif else foreach for while do switch return try catch finally throw " +
            "Write-Host Write-Output Get-ChildItem Set-Location Get-Content Set-Content Test-Path Join-Path Invoke-RestMethod")),
        new("shellscript", "Bash", [".sh", ".bash"], K(
            "if then else elif fi for while do done case esac function return local export echo exit cd ls grep sed awk")),
        new("markdown", "Markdown", [".md", ".markdown"], []),
    ];

    public static LanguageInfo? Detect(string path)
    {
        var ext = Path.GetExtension(path);
        return All.FirstOrDefault(l => l.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase));
    }
}
