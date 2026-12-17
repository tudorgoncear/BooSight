using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Markup;

namespace Boo.Services;

/// <summary>
/// Interface languages: English (the text written in the code) and Spanish (Assets/i18n/es.json, English → Spanish).
/// The key is the English text itself, so anything not translated shows in English, never empty.
/// A key may carry a context after «@@» («New@@f») when Spanish needs a different word for the same English;
/// that part is never shown.
/// The language is chosen in Settings (Automatic = Windows' language: Spanish if Windows is in Spanish, otherwise English)
/// and applies the next time BooSight opens.
/// </summary>
public static class Loc
{
    private const string ContextMark = "@@";
    private static Dictionary<string, string> _es = new(StringComparer.Ordinal);
    private static bool _ready;

    /// <summary>«es» or «en».</summary>
    public static string Language { get; private set; } = "es";

    public static bool IsEnglish { get { EnsureReady(); return Language == "en"; } }

    /// <summary>For hand-formatted dates and numbers: en-US in English, es-ES in Spanish.</summary>
    public static CultureInfo Culture => CultureInfo.GetCultureInfo(IsEnglish ? "en-US" : "es-ES");

    /// <summary>What the user chose (null = automatic). Read from settings.json directly: it's needed before anything else.</summary>
    private static string? Chosen()
    {
        try
        {
            var file = AppPaths.In("settings.json");
            if (File.Exists(file))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String) return l.GetString();
            }
            // What was chosen in the installer (doesn't create settings.json: that would make BooSight think it was already set up).
            var installer = AppPaths.In(InstallerChoiceFile);
            return File.Exists(installer) ? File.ReadAllText(installer).Trim() : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// At startup, on the window thread: the culture (dates, numbers) is fixed on the thread that asks for it first,
    /// and if that happened on a background thread, the window kept Spanish dates.
    /// </summary>
    public static void Init() => EnsureReady();

    /// <summary>Spanish no matter what (for exporting). Call before any <see cref="T"/>.</summary>
    public static void UseOriginal()
    {
        _ready = true;
        Language = "es";
        LoadSpanish();
    }

    /// <summary>English no matter what (for the guide for AIs). Call before any <see cref="T"/>.</summary>
    public static void UseEnglish()
    {
        _ready = true;
        Language = "en";
    }

    private static void LoadSpanish()
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("BooSight.i18n.es.json");
            if (s is not null)
                _es = JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? _es;
        }
        catch (Exception ex) { BooLog.Error("read the translations", ex); }
    }

    /// <summary>The language chosen in the installer. Deleted when one is chosen in Settings (also «Automatic»).</summary>
    public const string InstallerChoiceFile = "idioma-instalador.txt";

    /// <summary>The language it starts with: the chosen one or, on automatic, Windows' (Spanish, otherwise English).</summary>
    public static string Resolve(string? chosen) =>
        chosen is "es" or "en" ? chosen : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "es" ? "es" : "en";

    private static void EnsureReady()
    {
        if (_ready) return;
        _ready = true;
        Language = Resolve(Chosen());
        if (Language == "es") LoadSpanish();
        if (Language == "en")
        {
            // Formatting too: dates («Nov 25») and numbers («1,234.5») as in English, even if Windows is in Spanish.
            var culture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
            CultureInfo.CurrentCulture = culture;
        }
    }

    /// <summary>
    /// The instructions for the AI are written in English; when the interface is in Spanish this line is added so the AI writes to the developer in Spanish.
    /// </summary>
    public static string AiLanguageNote
    {
        get
        {
            EnsureReady();
            return IsEnglish
                ? ""
                : "IMPORTANT: the developer uses BooSight in Spanish. Write everything meant for them (explanations, answers, handoffs, reports) in Spanish, even though these instructions are in English.\n";
        }
    }

    /// <summary>The text in the interface language.</summary>
    public static string T(string en)
    {
        EnsureReady();
        if (Language == "es" && _es.TryGetValue(en, out var t) && t.Length > 0) return t;
        return StripContext(en);
    }

    /// <summary>With placeholders: <c>F("Couldn't open {0}", name)</c>.</summary>
    public static string F(string en, params object?[] args)
    {
        var format = T(en);
        try { return string.Format(format, args); }
        catch (FormatException) { return string.Format(StripContext(en), args); } // a badly written translation never breaks anything
    }

    private static string StripContext(string key) => key.IndexOf(ContextMark, StringComparison.Ordinal) is var at and >= 0 ? key[..at] : key;
}

/// <summary>In XAML: <c>Text="{loc:T 'Open project…'}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : MarkupExtension
{
    public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Text);
}
