using System.Globalization;
using System.Text;
using System.Windows.Media;

namespace Boo.Models;

public sealed record CategoryInfo(string Key, string Label, Color Color);

/// <summary>Decision categories. AIs send free text and it's normalised here to a known key.</summary>
public static class Categories
{
    public static readonly IReadOnlyList<CategoryInfo> All =
    [
        new("arquitectura",  Loc.T("Architecture"),  Color.FromRgb(0x6E, 0x9B, 0xFF)),
        new("codigo",        Loc.T("Code"),        Color.FromRgb(0x57, 0xD9, 0x8A)),
        new("datos",         Loc.T("Data / DB"),    Color.FromRgb(0x2E, 0xE6, 0xC4)),
        new("dependencia",   Loc.T("Dependency"),   Color.FromRgb(0xE9, 0xB9, 0x49)),
        new("seguridad",     Loc.T("Security"),     Color.FromRgb(0xFF, 0x5A, 0x5A)),
        new("rendimiento",   Loc.T("Performance"),   Color.FromRgb(0x9B, 0xE1, 0x5D)),
        new("refactor",      Loc.T("Refactor"),      Color.FromRgb(0xF5, 0x9A, 0xCB)),
        new("configuracion", Loc.T("Configuration"), Color.FromRgb(0xBA, 0xC6, 0xD8)),
        new("otro",          Loc.T("Other"),          Color.FromRgb(0x8D, 0x9A, 0xB2)),
    ];

    public const string KeysForPrompt =
        "arquitectura | codigo | datos | dependencia | seguridad | rendimiento | refactor | configuracion | otro";

    public static CategoryInfo Get(string? key) =>
        All.FirstOrDefault(c => c.Key == key) ?? All[^1];

    public static string Normalize(string? raw)
    {
        var k = RemoveAccents((raw ?? "").Trim().ToLowerInvariant());
        if (All.Any(c => c.Key == k)) return k;

        return k switch
        {
            "architecture" or "arch" or "diseno" or "design" => "arquitectura",
            "code" or "implementacion" or "implementation" => "codigo",
            "data" or "database" or "bd" or "db" or "schema" or "esquema" or "sql" or "modelo" => "datos",
            "dependency" or "library" or "libreria" or "paquete" or "package" or "nuget" => "dependencia",
            "security" or "auth" => "seguridad",
            "performance" or "perf" => "rendimiento",
            "refactoring" or "refactorizacion" => "refactor",
            "config" or "configuration" or "infra" or "infraestructura" => "configuracion",
            _ => "otro",
        };
    }

    internal static string RemoveAccents(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
