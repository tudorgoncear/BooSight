using System.Windows.Media;

namespace Boo.Models;

/// <summary>Application layer a decision affects: frontend, backend, fullstack or infrastructure.</summary>
public static class Layers
{
    public static readonly IReadOnlyList<CategoryInfo> All =
    [
        new("frontend",        Loc.T("Frontend"),        Color.FromRgb(0x33, 0xD6, 0xF5)),
        new("backend",         Loc.T("Backend"),         Color.FromRgb(0xFF, 0x8C, 0x42)),
        new("fullstack",       Loc.T("Fullstack"),       Color.FromRgb(0xC3, 0xEA, 0x3C)),
        new("infraestructura", Loc.T("Infrastructure"), Color.FromRgb(0xFF, 0x7A, 0xA8)),
        new("sin-indicar",     Loc.T("No layer"),        Color.FromRgb(0x8D, 0x9A, 0xB2)),
    ];

    public const string KeysForPrompt = "frontend | backend | fullstack | infraestructura";

    public static CategoryInfo Get(string? key) =>
        All.FirstOrDefault(c => c.Key == key) ?? All[^1];

    public static string Normalize(string? raw)
    {
        var k = Categories.RemoveAccents((raw ?? "").Trim().ToLowerInvariant()).Replace(" ", "").Replace("_", "-");
        if (All.Any(c => c.Key == k)) return k;

        return k switch
        {
            "front" or "front-end" or "ui" or "cliente" or "client" or "web" or "vista" or "view" => "frontend",
            "back" or "back-end" or "api" or "server" or "servidor" or "servicio" or "service" => "backend",
            "full" or "full-stack" or "ambos" or "both" or "todo" => "fullstack",
            "infra" or "infrastructure" or "devops" or "ci" or "cd" or "despliegue" or "deploy" or "bd" or "db" or "database" => "infraestructura",
            _ => "sin-indicar",
        };
    }
}
