using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Boo.Models;
using Boo.Services;

namespace Boo.Themes;

/// <summary>
/// BooSight's three themes. Only the colour and elevation layer changes: the ghost, the fonts, the shapes and the
/// motion are the same. The change is live: the colour dictionary in Application.Resources is replaced
/// (the UI uses DynamicResource) and whatever reads colours from code (title bar, editor, syntax highlighting)
/// is notified with <see cref="Changed"/>.
/// </summary>
public static class ThemeManager
{
    public const string Tradicional = "tradicional", Oscuro = "oscuro", Claro = "claro";

    public static string Current { get; private set; } = Tradicional;
    public static bool IsLight => Current == Claro;

    /// <summary>Raised after applying a theme (with the new resources already in place).</summary>
    public static event Action? Changed;

    private static ResourceDictionary? _active;
    private static SettingsStore? _settings;

    public static string Normalize(string? name) => name is Oscuro or Claro ? name : Tradicional;

    public static Uri UriFor(string name) => new($"pack://application:,,,/Themes/{FileName(Normalize(name))}.xaml");

    private static string FileName(string name) => name switch { Oscuro => "Oscuro", Claro => "Claro", _ => "Tradicional" };

    /// <summary>A specific theme's dictionary, for the picker's previews.</summary>
    public static ResourceDictionary Load(string name) => new() { Source = UriFor(name) };

    public static void Init(SettingsStore settings) => _settings = settings;

    /// <summary>Applies the theme across the app (open windows included).</summary>
    public static void Apply(string? name)
    {
        name = Normalize(name);
        var merged = Application.Current.Resources.MergedDictionaries;
        var dict = Load(name);

        // Removes the previous theme dictionary (App.xaml's the first time).
        var old = _active ?? merged.FirstOrDefault(d => d.Source?.OriginalString.Contains("/Themes/", StringComparison.OrdinalIgnoreCase) == true);
        if (old is not null) merged.Remove(old);
        merged.Add(dict);
        _active = dict;
        Current = name;

        UpdateDataBrushes();
        foreach (Window w in Application.Current.Windows) ApplyChrome(w);
        Changed?.Invoke();
    }

    /// <summary>What the user chooses: applied and saved (copying the settings so no fields are lost).</summary>
    public static void Choose(string name)
    {
        if (Normalize(name) != Current) Apply(name);
        Persist();
    }

    public static void Persist()
    {
        if (_settings is null) return;
        var s = _settings.Current.Copy();
        s.Theme = Current;
        _settings.Save(s);
    }

    // ───────────── Layer and category colours ─────────────
    // Shared, unfrozen brushes: on a theme change their Color is changed and everything using them
    // repaints by itself (bindings with a converter aren't re-evaluated).

    private static readonly Dictionary<string, SolidColorBrush> DataBrushes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>In light, darker and more saturated versions so pill text passes contrast.</summary>
    private static readonly Dictionary<string, Color> LightLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["frontend"] = Color.FromRgb(0x06, 0x72, 0x8F),
        ["backend"] = Color.FromRgb(0xB3, 0x4A, 0x00),
        ["fullstack"] = Color.FromRgb(0x52, 0x72, 0x00),
        ["infraestructura"] = Color.FromRgb(0xB0, 0x1E, 0x5C),
        ["sin-indicar"] = Color.FromRgb(0x6B, 0x67, 0x5E),
    };
    private static readonly Dictionary<string, Color> LightCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["arquitectura"] = Color.FromRgb(0x2B, 0x5B, 0xC8),
        ["codigo"] = Color.FromRgb(0x18, 0x83, 0x48),
        ["datos"] = Color.FromRgb(0x07, 0x7E, 0x6C),
        ["dependencia"] = Color.FromRgb(0x9A, 0x6A, 0x00),
        ["seguridad"] = Color.FromRgb(0xC2, 0x35, 0x2F),
        ["rendimiento"] = Color.FromRgb(0x4A, 0x80, 0x10),
        ["refactor"] = Color.FromRgb(0xAE, 0x35, 0x7D),
        ["configuracion"] = Color.FromRgb(0x5B, 0x63, 0x70),
        ["otro"] = Color.FromRgb(0x6B, 0x67, 0x5E),
    };

    public static Brush DataBrush(bool isLayer, string? key, bool background)
    {
        var info = isLayer ? Layers.Get(key) : Categories.Get(key);
        var id = $"{(isLayer ? "L" : "C")}:{info.Key}:{(background ? "bg" : "fg")}";
        if (!DataBrushes.TryGetValue(id, out var brush))
            DataBrushes[id] = brush = new SolidColorBrush(DataColor(isLayer, info.Key, info.Color, background));
        return brush;
    }

    private static Color DataColor(bool isLayer, string key, Color vivid, bool background)
    {
        var c = IsLight && (isLayer ? LightLayers : LightCategories).TryGetValue(key, out var light) ? light : vivid;
        return background ? Color.FromArgb(IsLight ? (byte)0x22 : (byte)0x2E, c.R, c.G, c.B) : c;
    }

    // ───────────── Tree colours: each workspace project and each file type ─────────────

    private static Color Hex(string h) => (Color)ColorConverter.ConvertFromString(h);

    /// <summary>(dark and traditional, light). In light, darker so they read on white.</summary>
    private static readonly Dictionary<string, (Color Dark, Color Light)> Tints = new()
    {
        // Workspace projects, in order
        ["p0"] = (Hex("#6EA8FE"), Hex("#1F5FCC")), // blue
        ["p1"] = (Hex("#4CC38A"), Hex("#137A4A")), // verde
        ["p2"] = (Hex("#B794F6"), Hex("#6B3FC4")), // violet
        ["p3"] = (Hex("#F2A35E"), Hex("#B05A0E")), // naranja
        ["p4"] = (Hex("#F07EB4"), Hex("#B0306E")), // rosa
        ["p5"] = (Hex("#3DD1C1"), Hex("#0B7C70")), // turquesa
        ["p6"] = (Hex("#E8C95A"), Hex("#8A6D00")), // amarillo
        // File types (soft colours)
        ["csharp"] = (Hex("#B48CF2"), Hex("#6E3FC0")),
        ["razor"] = (Hex("#8FA8F5"), Hex("#3550B8")),
        ["ts"] = (Hex("#5EA8F2"), Hex("#1A62B0")),
        ["js"] = (Hex("#E8CF5A"), Hex("#8C7300")),
        ["web"] = (Hex("#F0845C"), Hex("#B4441C")),
        ["style"] = (Hex("#5FB8F0"), Hex("#1C70A8")),
        ["py"] = (Hex("#6FA3D9"), Hex("#2D5F96")),
        ["data"] = (Hex("#E5B35C"), Hex("#94620A")),
        ["yaml"] = (Hex("#E0727F"), Hex("#A8303F")),
        ["md"] = (Hex("#7FB2E0"), Hex("#2F6699")),
        ["image"] = (Hex("#C08BE0"), Hex("#7C3FA8")),
        ["shell"] = (Hex("#7DC97D"), Hex("#2E7D32")),
        ["project"] = (Hex("#9E9AF0"), Hex("#4B47B8")),
        ["sql"] = (Hex("#E39A4F"), Hex("#9A5512")),
        ["docker"] = (Hex("#4FB3E8"), Hex("#11679A")),
        ["git"] = (Hex("#E8735A"), Hex("#B23A1E")),
        // Project languages (the mark on tree folders)
        ["fsharp"] = (Hex("#5FB0E0"), Hex("#1B6896")),
        ["vb"] = (Hex("#A58BE8"), Hex("#5A3FAE")),
        ["rust"] = (Hex("#E8A27C"), Hex("#A04E1E")),
        ["go"] = (Hex("#4FCDE8"), Hex("#0A7A94")),
        ["java"] = (Hex("#F0975A"), Hex("#B0520E")),
        ["kotlin"] = (Hex("#B08CFF"), Hex("#6A3FD0")),
        ["php"] = (Hex("#9AA2E0"), Hex("#4A53A8")),
        ["ruby"] = (Hex("#EE6E74"), Hex("#B02A33")),
        ["dart"] = (Hex("#3FCFC4"), Hex("#0A7D75")),
        ["swift"] = (Hex("#F57E5E"), Hex("#C0401F")),
        ["elixir"] = (Hex("#B88AD0"), Hex("#6E3E8A")),
        ["cpp"] = (Hex("#7FAEE0"), Hex("#2B5F9C")),
        // Frameworks (the label next to the folder)
        ["react"] = (Hex("#5FD4F0"), Hex("#0A7C99")),
        ["angular"] = (Hex("#F0626E"), Hex("#C0182A")),
        ["vue"] = (Hex("#4FC08D"), Hex("#16794C")),
        ["svelte"] = (Hex("#F7744A"), Hex("#C23E10")),
        ["django"] = (Hex("#5CC48A"), Hex("#0C5E33")),
    };
    private static readonly Dictionary<string, SolidColorBrush> TintBrushes = new();

    /// <summary>Brush for a tree colour (null if that key doesn't exist).</summary>
    public static Brush? TintBrush(string? key)
    {
        if (key is null || !Tints.TryGetValue(key, out var c)) return null;
        if (!TintBrushes.TryGetValue(key, out var brush))
            TintBrushes[key] = brush = new SolidColorBrush(IsLight ? c.Light : c.Dark);
        return brush;
    }

    private static void UpdateDataBrushes()
    {
        foreach (var (key, brush) in TintBrushes)
            brush.Color = IsLight ? Tints[key].Light : Tints[key].Dark;
        foreach (var (id, brush) in DataBrushes)
        {
            var parts = id.Split(':');
            bool isLayer = parts[0] == "L";
            var info = isLayer ? Layers.Get(parts[1]) : Categories.Get(parts[1]);
            brush.Color = DataColor(isLayer, info.Key, info.Color, parts[2] == "bg");
        }
    }

    // ───────────── Title bar (DWM, Windows 11) ─────────────

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    private static Color ResColor(string key, Color fallback) =>
        Application.Current.TryFindResource(key) is Color c ? c : fallback;

    /// <summary>Title bar in the rail colour, in light or dark mode depending on the theme.</summary>
    public static void ApplyChrome(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = IsLight ? 0 : 1;
        int caption = ColorRef(ResColor("TitleBarColor", Color.FromRgb(0x0B, 0x12, 0x20)));
        int text = ColorRef(ResColor("TitleTextColor", Color.FromRgb(0x9D, 0xAA, 0xC2)));
        int border = ColorRef(ResColor("WindowBorderColor", Color.FromRgb(0x26, 0x34, 0x4D)));
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));    // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
        DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));    // DWMWA_TEXT_COLOR
        DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));  // DWMWA_BORDER_COLOR
    }

    // ───────────── Theme scope for previews ─────────────

    /// <summary>
    /// ThemeManager.Scope="claro" on an element makes its content use that theme's colours
    /// (DynamicResources look in the element's resources first). For the picker thumbnails.
    /// </summary>
    public static readonly DependencyProperty ScopeProperty = DependencyProperty.RegisterAttached(
        "Scope", typeof(string), typeof(ThemeManager), new PropertyMetadata(null, (d, e) =>
        {
            if (d is FrameworkElement fe && e.NewValue is string name)
            {
                fe.Resources = new ResourceDictionary();
                fe.Resources.MergedDictionaries.Add(Load(name));
            }
        }));

    public static void SetScope(DependencyObject d, string value) => d.SetValue(ScopeProperty, value);
    public static string GetScope(DependencyObject d) => (string)d.GetValue(ScopeProperty);
}
