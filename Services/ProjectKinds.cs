using System.IO;
using System.Text.Json;

namespace Boo.Services;

/// <summary>
/// What a project is, from its project files: the language (folder icon in the tree: «C#», «TS», «Go»…)
/// and, if known, the framework (the label next to it: React, Angular, ASP.NET Core, FastAPI…).
/// </summary>
public sealed record ProjectKind(string Abbr, string Name, string Tint, string Marker)
{
    public string? Framework { get; init; }
    /// <summary>Colour of the framework label (if it has none, the language's).</summary>
    public string? FrameworkTint { get; init; }
}

public static class ProjectKinds
{
    /// <summary>
    /// Looks at the folder's own files (doesn't descend into subfolders): «Api» with Api.csproj is C#, «web» with
    /// package.json and tsconfig.json is TypeScript (and with «react» in its dependencies, React)… Null if it isn't a project.
    /// </summary>
    public static ProjectKind? Detect(string dir)
    {
        HashSet<string> files;
        try
        {
            files = new(StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                files.Add(Path.GetFileName(f));
                if (++n > 400) break; // a folder with thousands of files isn't a project root
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return null; }
        if (files.Count == 0) return null;

        string? Ext(string ext) => files.FirstOrDefault(f => f.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        bool Has(string name) => files.Contains(name);
        string Read(string name)
        {
            try { var p = Path.Combine(dir, name); return new FileInfo(p).Length < 512_000 ? File.ReadAllText(p) : ""; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return ""; }
        }
        bool Mentions(string name, params string[] words)
        {
            var t = Read(name);
            return words.Any(w => t.Contains(w, StringComparison.OrdinalIgnoreCase));
        }

        // .NET
        foreach (var (ext, abbr, lang, tint) in new[] { (".csproj", "C#", "C#", "csharp"), (".fsproj", "F#", "F#", "fsharp"), (".vbproj", "VB", "Visual Basic", "vb") })
            if (Ext(ext) is { } proj) return new(abbr, lang, tint, proj) { Framework = DotNetFramework(Read(proj), dir), FrameworkTint = "csharp" };
        if ((Ext(".sln") ?? Ext(".slnx")) is { } sln) return new("C#", "C#", "csharp", sln) { Framework = Loc.T("solution") };

        if (Has("Cargo.toml"))
            return new("Rs", "Rust", "rust", "Cargo.toml") { Framework = Fw(Read("Cargo.toml"), ("tauri", "Tauri"), ("axum", "Axum"), ("actix-web", "Actix"), ("rocket", "Rocket"), ("bevy", "Bevy"), ("leptos", "Leptos")) };
        if (Has("go.mod"))
            return new("Go", "Go", "go", "go.mod") { Framework = Fw(Read("go.mod"), ("gin-gonic/gin", "Gin"), ("labstack/echo", "Echo"), ("gofiber/fiber", "Fiber"), ("go-chi/chi", "Chi"), ("wails", "Wails")) };
        if (Has("deno.json") || Has("deno.jsonc"))
            return new("De", "Deno", "ts", Has("deno.json") ? "deno.json" : "deno.jsonc") { Framework = Mentions(Has("deno.json") ? "deno.json" : "deno.jsonc", "fresh") ? "Fresh" : null };
        if (Has("package.json"))
        {
            bool ts = Has("tsconfig.json") || files.Any(f => f.StartsWith("tsconfig.", StringComparison.OrdinalIgnoreCase)) || Has("angular.json");
            var (fw, fwTint) = JsFramework(Read("package.json"), files);
            return (ts ? new ProjectKind("TS", "TypeScript", "ts", "package.json") : new ProjectKind("JS", "JavaScript", "js", "package.json"))
                with { Framework = fw, FrameworkTint = fwTint };
        }
        if (Has("pubspec.yaml"))
            return new("Dt", "Dart", "dart", "pubspec.yaml") { Framework = Mentions("pubspec.yaml", "flutter:") ? "Flutter" : null, FrameworkTint = "ts" };
        foreach (var m in new[] { "pyproject.toml", "requirements.txt", "setup.py", "Pipfile", "manage.py", "environment.yml" })
            if (Has(m))
            {
                var deps = string.Join("\n", new[] { "pyproject.toml", "requirements.txt", "Pipfile", "setup.py" }.Where(Has).Select(Read)).ToLowerInvariant();
                string? fw = Has("manage.py") || deps.Contains("django") ? "Django"
                    : deps.Contains("fastapi") ? "FastAPI" : deps.Contains("flask") ? "Flask" : deps.Contains("streamlit") ? "Streamlit"
                    : deps.Contains("gradio") ? "Gradio" : deps.Contains("torch") ? "PyTorch" : deps.Contains("tensorflow") ? "TensorFlow" : null;
                string? fwTint = fw switch { "Django" => "django", "FastAPI" => "dart", "Flask" => null, "Streamlit" or "Gradio" => "git", "PyTorch" or "TensorFlow" => "java", _ => null };
                return new("Py", "Python", "py", m) { Framework = fw, FrameworkTint = fwTint };
            }
        foreach (var m in new[] { "pom.xml", "build.gradle", "build.gradle.kts", "settings.gradle", "settings.gradle.kts" })
            if (Has(m))
            {
                bool kotlin = Directory.Exists(Path.Combine(dir, "src", "main", "kotlin")) || (m.EndsWith(".kts") && !Directory.Exists(Path.Combine(dir, "src", "main", "java")));
                var build = Read(m);
                string? fw = build.Contains("spring-boot", StringComparison.OrdinalIgnoreCase) || build.Contains("org.springframework", StringComparison.OrdinalIgnoreCase) ? "Spring"
                    : build.Contains("com.android", StringComparison.OrdinalIgnoreCase) ? "Android"
                    : build.Contains("quarkus", StringComparison.OrdinalIgnoreCase) ? "Quarkus" : build.Contains("ktor", StringComparison.OrdinalIgnoreCase) ? "Ktor" : null;
                return (kotlin ? new ProjectKind("Kt", "Kotlin", "kotlin", m) : new ProjectKind("Jv", "Java", "java", m))
                    with { Framework = fw, FrameworkTint = fw is "Spring" or "Android" ? "shell" : null };
            }
        if (Has("composer.json") || Has("artisan"))
            return new("Ph", "PHP", "php", Has("composer.json") ? "composer.json" : "artisan")
            { Framework = Has("artisan") ? "Laravel" : Mentions("composer.json", "symfony/framework") ? "Symfony" : Mentions("composer.json", "wordpress") ? "WordPress" : null, FrameworkTint = "ruby" };
        if (Has("Gemfile"))
            return new("Rb", "Ruby", "ruby", "Gemfile") { Framework = Mentions("Gemfile", "'rails'", "\"rails\"") ? "Rails" : Mentions("Gemfile", "sinatra") ? "Sinatra" : null };
        if (Has("Package.swift")) return new("Sw", "Swift", "swift", "Package.swift") { Framework = Mentions("Package.swift", "vapor") ? "Vapor" : null };
        if (Has("mix.exs")) return new("Ex", "Elixir", "elixir", "mix.exs") { Framework = Mentions("mix.exs", ":phoenix") ? "Phoenix" : null };
        if (Has("CMakeLists.txt")) return new("C++", "C/C++", "cpp", "CMakeLists.txt") { Framework = Mentions("CMakeLists.txt", "Qt5", "Qt6") ? "Qt" : null };
        if (Ext(".vcxproj") is { } vcx) return new("C++", "C++", "cpp", vcx);
        if (Has("Makefile") && files.Any(f => f.EndsWith(".c") || f.EndsWith(".cpp") || f.EndsWith(".h"))) return new("C", "C/C++", "cpp", "Makefile");
        // A standalone page (not another project's static folder: wwwroot, public, dist…)
        if (Has("index.html") && !new[] { "wwwroot", "public", "static", "dist", "build", "out", "assets", "docs" }.Contains(Path.GetFileName(dir.TrimEnd('\\', '/')), StringComparer.OrdinalIgnoreCase))
            return new("<>", "HTML", "web", "index.html");
        return null;
    }

    private static string? Fw(string text, params (string Needle, string Name)[] options) =>
        options.FirstOrDefault(o => text.Contains(o.Needle, StringComparison.OrdinalIgnoreCase)).Name;

    private static string? DotNetFramework(string proj, string dir)
    {
        bool Has(string s) => proj.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("UseMaui")) return ".NET MAUI";
        if (Has("UseWPF")) return "WPF";
        if (Has("UseWindowsForms")) return "WinForms";
        if (Has("Microsoft.NET.Sdk.BlazorWebAssembly") || Has("Components.WebAssembly")) return "Blazor";
        if (Has("Microsoft.NET.Sdk.Razor")) return "Razor";
        if (Has("Microsoft.NET.Sdk.Web"))
            return Directory.Exists(Path.Combine(dir, "Components")) && Directory.EnumerateFiles(Path.Combine(dir, "Components"), "*.razor", SearchOption.AllDirectories).Any()
                ? "Blazor" : "ASP.NET Core";
        if (Has("Microsoft.NET.Sdk.Worker")) return "Worker";
        if (Has("xunit") || Has("NUnit") || Has("MSTest")) return Loc.T("tests");
        if (Has("Avalonia")) return "Avalonia";
        if (Has("<OutputType>Exe</OutputType>") || Has("<OutputType>WinExe</OutputType>")) return Loc.T("console");
        return Loc.T("library");
    }

    /// <summary>The framework of a package.json (most specific first: Next before React, Nuxt before Vue).</summary>
    private static (string? Name, string? Tint) JsFramework(string json, HashSet<string> files)
    {
        var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            foreach (var key in new[] { "dependencies", "devDependencies", "peerDependencies" })
                if (doc.RootElement.TryGetProperty(key, out var d) && d.ValueKind == JsonValueKind.Object)
                    foreach (var p in d.EnumerateObject()) deps.Add(p.Name);
        }
        catch (JsonException) { }
        bool D(string name) => deps.Contains(name);
        if (D("next")) return ("Next.js", null);
        if (D("@remix-run/react") || D("@react-router/dev")) return ("Remix", null);
        if (D("gatsby")) return ("Gatsby", "image");
        if (D("expo")) return ("Expo", null);
        if (D("react-native")) return ("React Native", "react");
        if (D("@angular/core") || files.Contains("angular.json")) return ("Angular", "angular");
        if (D("nuxt")) return ("Nuxt", "vue");
        if (D("vue")) return ("Vue", "vue");
        if (D("@sveltejs/kit")) return ("SvelteKit", "svelte");
        if (D("svelte")) return ("Svelte", "svelte");
        if (D("astro")) return ("Astro", "svelte");
        if (D("solid-js")) return ("Solid", "ts");
        if (D("@builder.io/qwik")) return ("Qwik", "image");
        if (D("preact")) return ("Preact", "image");
        if (D("react")) return ("React", "react");
        if (D("electron")) return ("Electron", "react");
        if (D("@nestjs/core")) return ("NestJS", "angular");
        if (D("express")) return ("Express", null);
        if (D("fastify")) return ("Fastify", null);
        if (D("hono")) return ("Hono", "java");
        if (D("lit")) return ("Lit", "ts");
        if (D("vite")) return ("Vite", "image");
        return (null, null);
    }
}
