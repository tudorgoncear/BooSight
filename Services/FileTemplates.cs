using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Boo.Services;

/// <summary>
/// What a new file contains depending on its language: the C# class with its folder's namespace, the Go or Java package,
/// the React or Vue component… The project is inspected (the .csproj, go.mod, composer.json, neighbouring files) so
/// it matches the rest. Null: the file is created empty.
/// </summary>
public static partial class FileTemplates
{
    /// <summary>The user's own templates: «plantilla.cs», «plantilla.tsx»… (one per extension).</summary>
    public static string UserDir => Path.Combine(AppPaths.DataDir, "plantillas");

    /// <summary>
    /// What a new file contains. The project's own template wins (.boosight/plantillas/plantilla.cs), then
    /// the user's (%LocalAppData%\BooSight\plantillas\plantilla.cs) and if there's none, the built-in one.
    /// </summary>
    public static string? For(string path, string? root)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext.Length > 0 && CustomPath(ext, root) is { } custom) return Render(File.ReadAllText(custom), path, root);
            return Build(path, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static string? CustomPath(string ext, string? root)
    {
        if (root is not null && Path.Combine(root, ".boosight", "plantillas", "plantilla" + ext) is var mine && File.Exists(mine)) return mine;
        var user = Path.Combine(UserDir, "plantilla" + ext);
        return File.Exists(user) ? user : null;
    }

    /// <summary>
    /// The user's template for an extension, for editing. If there's none yet, it's created from the built-in one, already with the
    /// variables in place ({{Nombre}}, {{namespace}}…). Deleting it goes back to the built-in one.
    /// </summary>
    public static string EnsureUserTemplate(string ext, string sampleDir, string? root)
    {
        Directory.CreateDirectory(UserDir);
        WriteReadme();
        var target = Path.Combine(UserDir, "plantilla" + ext.ToLowerInvariant());
        if (File.Exists(target)) return target;
        var sample = Path.Combine(sampleDir, "NewSample" + ext);
        string text;
        try { text = Build(sample, root) ?? ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { text = ""; }
        if (Namespace(sample, root) is { Length: > 0 } ns)
            text = ext is ".go" ? text.Replace("package " + ns, "package {{namespace}}")
                : ns.Length > 2 ? text.Replace(ns, "{{namespace}}") : text;
        text = text.Replace("NewSample", "{{Nombre}}").Replace("newSample", "{{nombreCamel}}")
                   .Replace("new-sample", "{{nombre-kebab}}").Replace("New sample", "{{nombre}}");
        File.WriteAllText(target, text);
        return target;
    }

    public static void WriteReadme()
    {
        var readme = Path.Combine(UserDir, "LEEME.txt");
        if (File.Exists(readme)) return;
        File.WriteAllText(readme, string.Join("\r\n",
            "BooSight new file templates",
            "",
            "Each «plantilla.<extension>» file is what a new file with that extension contains:",
            "plantilla.cs for .cs files, plantilla.tsx for .tsx, plantilla.py for .py…",
            "You can create one for any extension, even if BooSight ships none.",
            "If you delete one, the built-in one comes back.",
            "",
            "For a specific project, put them in <project>\\.boosight\\plantillas\\ (they win over these).",
            "",
            "Variables:",
            "  {{Nombre}}         file name in PascalCase (user_profile.py → UserProfile)",
            "  {{nombre}}         file name as is, without extension",
            "  {{nombreCamel}}    en camelCase (userProfile)",
            "  {{nombre-kebab}}   in kebab-case (user-profile)",
            "  {{namespace}}      C#/F# namespace, Java/Kotlin/Go package or PHP namespace, depending on its folder",
            "  {{archivo}}        name with extension",
            "  {{carpeta}}        name of the folder where it's created",
            "  {{fecha}}          today's date (2026-12-12)",
            "  {{año}}            year",
            "") );
    }

    private static string Render(string template, string path, string? root)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var baseName = stem.Split('.')[0];
        string Ns() => Namespace(path, root) ?? "";
        var t = template
            .Replace("{{Nombre}}", Pascal(baseName))
            .Replace("{{nombre}}", stem)
            .Replace("{{nombreCamel}}", Camel(baseName))
            .Replace("{{nombre-kebab}}", Kebab(baseName))
            .Replace("{{archivo}}", Path.GetFileName(path))
            .Replace("{{carpeta}}", Path.GetFileName(Path.GetDirectoryName(path)))
            .Replace("{{fecha}}", DateTime.Now.ToString("yyyy-MM-dd"))
            .Replace("{{año}}", DateTime.Now.Year.ToString());
        if (t.Contains("{{namespace}}")) t = t.Replace("{{namespace}}", Ns());
        return t;
    }

    /// <summary>The value of {{namespace}}: .NET or PHP namespace, Java/Kotlin/Go package.</summary>
    private static string? Namespace(string path, string? root)
    {
        var dir = Path.GetDirectoryName(path)!;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" or ".razor" or ".vb" => DotNetNamespace(dir, root, ".csproj") ?? DotNetNamespace(dir, root, ".vbproj") ?? Ident(Path.GetFileName(dir)),
            ".fs" => DotNetNamespace(dir, root, ".fsproj"),
            ".java" or ".kt" => JvmPackage(dir, "kotlin", semicolon: false).Replace("package ", "").Trim() is { Length: > 0 } p ? p : null,
            ".go" => GoPackageOf(dir, Path.GetFileNameWithoutExtension(path)),
            ".php" => PhpNamespace(dir, root),
            _ => null,
        };
    }

    private static string? Build(string path, string? root)
    {
        var dir = Path.GetDirectoryName(path)!;
        var file = Path.GetFileName(path);
        var stem = Path.GetFileNameWithoutExtension(path);
        var baseName = stem.Split('.')[0];                       // «user.service» → «user»
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var pascal = Pascal(baseName);
        string? t = ext switch
        {
            // Counter.razor.cs, MainWindow.xaml.cs, Index.cshtml.cs: the other (partial) half of its component or window
            ".cs" when stem.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) || stem.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)
                    || stem.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) => CodeBehind(dir, stem, root),
            ".cs" => CSharp(dir, stem, root),
            ".razor" => Razor(dir, stem),
            ".vb" => $"Public Class {Ident(stem)}\n\nEnd Class\n",
            ".fs" => $"module {(DotNetNamespace(dir, root, ".fsproj") is { } ns ? ns + "." : "")}{Ident(stem)}\n\n",
            ".ts" => TypeScript(dir, file, baseName, pascal, root),
            ".tsx" => $"type {pascal}Props = {{}};\n\nexport default function {pascal}({{}}: {pascal}Props) {{\n  return <div>{pascal}</div>;\n}}\n",
            ".jsx" => $"export default function {pascal}() {{\n  return <div>{pascal}</div>;\n}}\n",
            ".js" or ".mjs" => $"export function {Camel(baseName)}() {{\n  \n}}\n",
            ".vue" => $"<script setup{(UsesTs(dir, root) ? " lang=\"ts\"" : "")}>\n\n</script>\n\n<template>\n  <div>{pascal}</div>\n</template>\n\n<style scoped>\n\n</style>\n",
            ".svelte" => $"<script{(UsesTs(dir, root) ? " lang=\"ts\"" : "")}>\n\n</script>\n\n<div>{pascal}</div>\n\n<style>\n\n</style>\n",
            ".py" => Python(stem),
            ".go" => Go(dir, stem),
            ".rs" => Rust(dir, stem, pascal),
            ".java" => $"{JvmPackage(dir, "java")}public class {Ident(stem)} {{\n\n}}\n",
            ".kt" => $"{JvmPackage(dir, "kotlin", semicolon: false)}class {Ident(stem)} {{\n\n}}\n",
            ".php" => Php(dir, stem, root),
            ".rb" => $"class {pascal}\n  def initialize\n  end\nend\n",
            ".dart" => $"class {pascal} {{\n  const {pascal}();\n}}\n",
            ".swift" => $"import Foundation\n\nstruct {pascal} {{\n\n}}\n",
            ".ex" => $"defmodule {ElixirModule(dir, baseName, root)} do\n  @moduledoc \"\"\"\n  \"\"\"\nend\n",
            ".exs" => "",
            ".c" => stem.Equals("main", StringComparison.OrdinalIgnoreCase)
                ? "#include <stdio.h>\n\nint main(void) {\n    printf(\"Hola\\n\");\n    return 0;\n}\n"
                : File.Exists(Path.Combine(dir, stem + ".h")) ? $"#include \"{stem}.h\"\n\n" : "",
            ".h" => "#pragma once\n\n",
            ".cpp" or ".cc" => stem.Equals("main", StringComparison.OrdinalIgnoreCase)
                ? "#include <iostream>\n\nint main() {\n    std::cout << \"Hola\" << std::endl;\n    return 0;\n}\n"
                : File.Exists(Path.Combine(dir, stem + ".hpp")) ? $"#include \"{stem}.hpp\"\n\n"
                : File.Exists(Path.Combine(dir, stem + ".h")) ? $"#include \"{stem}.h\"\n\n" : "",
            ".hpp" => $"#pragma once\n\nclass {Ident(pascal)} {{\npublic:\n    {Ident(pascal)}() = default;\n}};\n",
            ".ps1" => "param()\n\nSet-StrictMode -Version Latest\n$ErrorActionPreference = 'Stop'\n\n",
            ".sh" => "#!/usr/bin/env bash\nset -euo pipefail\n\n",
            ".bat" or ".cmd" => "@echo off\nsetlocal\n\n",
            ".html" or ".htm" => $"<!doctype html>\n<html lang=\"es\">\n<head>\n  <meta charset=\"utf-8\">\n  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n  <title>{stem}</title>\n</head>\n<body>\n\n</body>\n</html>\n",
            ".md" => $"# {Words(stem)}\n\n",
            ".json" => "{\n}\n",
            ".sql" => $"-- {stem}\n\n",
            _ => null,
        };
        if (string.IsNullOrEmpty(t)) return t;
        return LineEnding(dir, ext) == "\r\n" ? t.Replace("\n", "\r\n") : t;
    }

    // ───────────── The extension suggested when creating a file ─────────────

    private static readonly HashSet<string> NotSuggested = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".lock", ".user", ".suo", ".gitignore", ".gitattributes", ".editorconfig", ".dockerignore",
    };

    /// <summary>
    /// The extension pre-filled when creating a file in <paramref name="folder"/>: the most common one in that folder
    /// (if at least two files have it) or, failing that, the one of the project it belongs to (.cs in a C# one, .tsx in the
    /// component folders of a React one, .py in a Python one…). Null: no suggestion.
    /// </summary>
    public static string? SuggestExtension(string folder, string? root)
    {
        try
        {
            var common = Directory.EnumerateFiles(folder).Take(300)
                .Select(f => Path.GetExtension(f).ToLowerInvariant())
                .Where(e => e.Length > 1 && !NotSuggested.Contains(e))
                .GroupBy(e => e).OrderByDescending(g => g.Count()).FirstOrDefault();
            if (common is not null && common.Count() >= 2) return common.Key;

            var kind = FindUp(folder, root, d => ProjectKinds.Detect(d) is { } k ? k.Abbr + "|" + k.Framework : null);
            if (kind is null) return common?.Key;
            var parts = kind.Split('|');
            var name = Path.GetFileName(folder.TrimEnd('\\', '/')).ToLowerInvariant();
            bool uiFolder = name is "components" or "component" or "pages" or "app" or "views" or "routes" or "screens" or "layouts" or "layout" or "shared" or "ui" or "widgets";
            string? fw = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
            bool reactish = fw is "React" or "Next.js" or "Remix" or "Gatsby" or "Expo" or "React Native" or "Preact";
            return parts[0] switch
            {
                "C#" => fw is "Blazor" or "Razor" && uiFolder ? ".razor" : ".cs",
                "F#" => ".fs",
                "VB" => ".vb",
                "TS" => reactish && uiFolder ? ".tsx" : fw is "Vue" or "Nuxt" && uiFolder ? ".vue" : fw is "Svelte" or "SvelteKit" && uiFolder ? ".svelte" : ".ts",
                "JS" => reactish && uiFolder ? ".jsx" : fw is "Vue" or "Nuxt" && uiFolder ? ".vue" : fw is "Svelte" or "SvelteKit" && uiFolder ? ".svelte" : ".js",
                "De" => ".ts",
                "Py" => ".py",
                "Go" => ".go",
                "Rs" => ".rs",
                "Jv" => ".java",
                "Kt" => ".kt",
                "Ph" => ".php",
                "Rb" => ".rb",
                "Dt" => ".dart",
                "Sw" => ".swift",
                "Ex" => ".ex",
                "C++" => ".cpp",
                "C" => ".c",
                "<>" => ".html",
                _ => common?.Key,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// When confirming the name: if another extension was already typed before the suggested one («Notes.md» + «.cs»), the
    /// typed one stays. «user.service» + «.ts» is still «user.service.ts» (service isn't an extension).
    /// </summary>
    public static string ApplySuggestion(string text, string? suggested)
    {
        if (suggested is null || !text.EndsWith(suggested, StringComparison.OrdinalIgnoreCase) || text.Length == suggested.Length) return text;
        var typed = text[..^suggested.Length];
        var typedExt = Path.GetExtension(typed);
        if (typedExt.Length > 1 && (Boo.Workspace.FileIcons.AbbrFor(typed) is not null || Boo.Workspace.FileIcons.KindFor(typed) != "file" || Boo.Workspace.FileIcons.TintFor(typed) is not null))
            return typed;
        return text;
    }

    // ───────────── Blazor ─────────────

    /// <summary>
    /// A Blazor component. In Pages/ (or Components/Pages/), a page with its route («/product-list») and its
    /// title; elsewhere, a component with a sample parameter.
    /// </summary>
    private static string Razor(string dir, string stem)
    {
        var name = Pascal(stem);
        if (stem.StartsWith('_')) return ""; // _Imports.razor and friends
        bool page = dir.Split(Path.DirectorySeparatorChar).Any(p => p.Equals("Pages", StringComparison.OrdinalIgnoreCase));
        if (page)
            return $"@page \"/{Kebab(stem)}\"\n\n<PageTitle>{Words(stem)}</PageTitle>\n\n<h1>{Words(stem)}</h1>\n\n@code {{\n    protected override async Task OnInitializedAsync()\n    {{\n        await Task.CompletedTask;\n    }}\n}}\n";
        return $"<div class=\"{Kebab(stem)}\">\n    @ChildContent\n</div>\n\n@code {{\n    [Parameter] public RenderFragment? ChildContent {{ get; set; }}\n}}\n";
    }

    private static string CodeBehind(string dir, string stem, string? root)
    {
        var name = Ident(Path.GetFileNameWithoutExtension(stem));
        var ns = DotNetNamespace(dir, root, ".csproj") ?? Ident(Path.GetFileName(dir));
        bool fileScoped = CSharpStyle(dir, root) ?? true;
        var body = $"public partial class {name}\n{{\n\n}}\n";
        return fileScoped ? $"namespace {ns};\n\n{body}" : $"namespace {ns}\n{{\n{Indent(body)}}}\n";
    }

    // ───────────── C# ─────────────

    private static string CSharp(string dir, string stem, string? root)
    {
        var name = Ident(stem);
        var ns = DotNetNamespace(dir, root, ".csproj") ?? Ident(Path.GetFileName(dir));
        bool fileScoped = CSharpStyle(dir, root) ?? true;
        string kind = name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]) ? "interface" : "class";
        string extends = name.EndsWith("Attribute") && name.Length > 9 ? " : Attribute" : name.EndsWith("Exception") && name.Length > 9 ? " : Exception" : "";
        string usings = extends.Length > 0 && !ImplicitUsings(dir, root) ? "using System;\n\n" : "";
        var body = $"public {kind} {name}{extends}\n{{\n\n}}\n";
        return fileScoped
            ? $"{usings}namespace {ns};\n\n{body}"
            : $"{usings}namespace {ns}\n{{\n{Indent(body)}}}\n";
    }

    private static string Indent(string s) =>
        string.Join("\n", s.TrimEnd('\n').Split('\n').Select(l => l.Length > 0 ? "    " + l : l)) + "\n";

    /// <summary>RootNamespace of the nearest .csproj (or its name) + the folders down to here.</summary>
    private static string? DotNetNamespace(string dir, string? root, string projExt)
    {
        var proj = FindUp(dir, root, d => Directory.EnumerateFiles(d, "*" + projExt).FirstOrDefault());
        if (proj is null) return null;
        var projDir = Path.GetDirectoryName(proj)!;
        var text = File.ReadAllText(proj);
        var m = RootNs().Match(text);
        var ns = m.Success ? m.Groups[1].Value.Trim() : Path.GetFileNameWithoutExtension(proj);
        var rel = Path.GetRelativePath(projDir, dir);
        var parts = new List<string> { string.Join('.', ns.Split('.').Select(Ident)) };
        if (rel != ".") parts.AddRange(rel.Split(Path.DirectorySeparatorChar).Select(Ident));
        return string.Join('.', parts);
    }

    /// <summary>Do the project's .cs files use «namespace X;»? (null if none has a namespace: then yes, the modern one).</summary>
    private static bool? CSharpStyle(string dir, string? root)
    {
        var projDir = FindUp(dir, root, d => Directory.EnumerateFiles(d, "*.csproj").Any() ? d : null) ?? dir;
        int n = 0;
        foreach (var f in Directory.EnumerateFiles(projDir, "*.cs", SearchOption.AllDirectories))
        {
            if (f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            if (++n > 30) break;
            foreach (var line in File.ReadLines(f).Take(60))
            {
                var l = line.Trim();
                if (!l.StartsWith("namespace ")) continue;
                return l.EndsWith(';');
            }
        }
        return null;
    }

    private static bool ImplicitUsings(string dir, string? root)
    {
        var proj = FindUp(dir, root, d => Directory.EnumerateFiles(d, "*.csproj").FirstOrDefault());
        return proj is not null && File.ReadAllText(proj).Contains("<ImplicitUsings>enable", StringComparison.OrdinalIgnoreCase);
    }

    // ───────────── TypeScript / JavaScript ─────────────

    private static string TypeScript(string dir, string file, string baseName, string pascal, string? root)
    {
        var lower = file.ToLowerInvariant();
        bool angular = FindUp(dir, root, d => File.Exists(Path.Combine(d, "angular.json")) ? d : null) is not null;
        if (lower.EndsWith(".d.ts")) return "";
        if (lower.EndsWith(".spec.ts") || lower.EndsWith(".test.ts"))
            return $"describe('{baseName}', () => {{\n  it('works', () => {{\n\n  }});\n}});\n";
        if (angular && lower.EndsWith(".component.ts"))
        {
            var kebab = Kebab(baseName);
            return $"import {{ Component }} from '@angular/core';\n\n@Component({{\n  selector: 'app-{kebab}',\n  standalone: true,\n  imports: [],\n  template: `<p>{kebab}</p>`,\n}})\nexport class {pascal}Component {{\n\n}}\n";
        }
        if (angular && lower.EndsWith(".service.ts"))
            return $"import {{ Injectable }} from '@angular/core';\n\n@Injectable({{ providedIn: 'root' }})\nexport class {pascal}Service {{\n\n}}\n";
        if (lower.EndsWith(".controller.ts") && Mentions(dir, root, "@nestjs/core"))
            return $"import {{ Controller, Get }} from '@nestjs/common';\n\n@Controller('{Kebab(baseName)}')\nexport class {pascal}Controller {{\n  @Get()\n  findAll() {{\n    return [];\n  }}\n}}\n";
        if (lower.EndsWith(".service.ts") && Mentions(dir, root, "@nestjs/core"))
            return $"import {{ Injectable }} from '@nestjs/common';\n\n@Injectable()\nexport class {pascal}Service {{\n\n}}\n";
        if (char.IsUpper(baseName[0])) return $"export class {pascal} {{\n\n}}\n";
        return $"export function {Camel(baseName)}() {{\n  \n}}\n";
    }

    private static bool UsesTs(string dir, string? root) =>
        FindUp(dir, root, d => File.Exists(Path.Combine(d, "tsconfig.json")) ? d : File.Exists(Path.Combine(d, "package.json")) ? "" : null) is { Length: > 0 };

    private static bool Mentions(string dir, string? root, string dep)
    {
        var pkg = FindUp(dir, root, d => File.Exists(Path.Combine(d, "package.json")) ? Path.Combine(d, "package.json") : null);
        return pkg is not null && File.ReadAllText(pkg).Contains($"\"{dep}\"");
    }

    // ───────────── Python, Go, Rust ─────────────

    private static string Python(string stem)
    {
        if (stem.StartsWith("test_") || stem.EndsWith("_test"))
            return $"def test_{stem.Replace("test_", "").Replace("_test", "")}() -> None:\n    assert True\n";
        if (stem == "__init__") return "";
        if (stem is "main" or "app" or "__main__")
            return "def main() -> None:\n    print(\"Hola\")\n\n\nif __name__ == \"__main__\":\n    main()\n";
        return $"\"\"\"{Words(stem)}.\"\"\"\n\n\n";
    }

    private static string GoPackageOf(string dir, string stem)
    {
        string? pkg = null;
        foreach (var f in Directory.EnumerateFiles(dir, "*.go"))
        {
            var m = File.ReadLines(f).Take(40).Select(l => GoPackage().Match(l)).FirstOrDefault(m => m.Success);
            if (m is not null) { pkg = m.Groups[1].Value; if (!pkg.EndsWith("_test")) break; }
        }
        return pkg ?? (File.Exists(Path.Combine(dir, "go.mod")) || stem == "main" ? "main" : GoIdent(Path.GetFileName(dir)));
    }

    private static string Go(string dir, string stem)
    {
        var pkg = GoPackageOf(dir, stem);
        if (stem.EndsWith("_test"))
            return $"package {pkg}\n\nimport \"testing\"\n\nfunc Test{Pascal(stem[..^5])}(t *testing.T) {{\n\n}}\n";
        return pkg == "main" && stem == "main"
            ? "package main\n\nimport \"fmt\"\n\nfunc main() {\n\tfmt.Println(\"Hola\")\n}\n"
            : $"package {pkg}\n\n";
    }

    private static string Rust(string dir, string stem, string pascal)
    {
        if (stem == "main" || Path.GetFileName(dir) == "bin") return "fn main() {\n    println!(\"Hola\");\n}\n";
        if (stem is "lib" or "mod") return "";
        return $"pub struct {pascal} {{}}\n\nimpl {pascal} {{\n    pub fn new() -> Self {{\n        Self {{}}\n    }}\n}}\n";
    }

    // ───────────── Java / Kotlin, PHP, Elixir ─────────────

    /// <summary>«package com.example.app;» from the path after src/main/java (or src/).</summary>
    private static string JvmPackage(string dir, string lang, bool semicolon = true)
    {
        var parts = dir.Split(Path.DirectorySeparatorChar);
        int i = Array.FindLastIndex(parts, p => p.Equals(lang, StringComparison.OrdinalIgnoreCase) || p.Equals("java", StringComparison.OrdinalIgnoreCase));
        if (i < 0) i = Array.FindLastIndex(parts, p => p.Equals("src", StringComparison.OrdinalIgnoreCase));
        if (i < 0 || i == parts.Length - 1) return "";
        return $"package {string.Join('.', parts[(i + 1)..].Select(p => Ident(p).ToLowerInvariant()))}{(semicolon ? ";" : "")}\n\n";
    }

    private static string Php(string dir, string stem, string? root)
    {
        var ns = PhpNamespace(dir, root);
        var nsLine = ns is null ? "" : $"namespace {ns};\n\n";
        return $"<?php\n\ndeclare(strict_types=1);\n\n{nsLine}class {Ident(Pascal(stem))}\n{{\n\n}}\n";
    }

    private static string? PhpNamespace(string dir, string? root)
    {
        string? ns = null;
        var composer = FindUp(dir, root, d => File.Exists(Path.Combine(d, "composer.json")) ? Path.Combine(d, "composer.json") : null);
        if (composer is not null)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(composer));
            if (doc.RootElement.TryGetProperty("autoload", out var a) && a.TryGetProperty("psr-4", out var psr) && psr.ValueKind == JsonValueKind.Object)
                foreach (var p in psr.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) continue;
                    var baseDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(composer)!, p.Value.GetString()!));
                    var rel = Path.GetRelativePath(baseDir, dir);
                    if (rel.StartsWith("..")) continue;
                    ns = p.Name.TrimEnd('\\') + (rel == "." ? "" : "\\" + string.Join('\\', rel.Split(Path.DirectorySeparatorChar).Select(Ident)));
                    break;
                }
        }
        return ns;
    }

    private static string ElixirModule(string dir, string baseName, string? root)
    {
        var parts = dir.Split(Path.DirectorySeparatorChar);
        int i = Array.FindLastIndex(parts, p => p is "lib" or "test");
        var mods = i < 0 ? new List<string>() : parts[(i + 1)..].Select(Pascal).ToList();
        mods.Add(Pascal(baseName));
        return string.Join('.', mods);
    }

    // ───────────── Utilities ─────────────

    /// <summary>Walks up folder by folder (not past the project root) until <paramref name="pick"/> finds something.</summary>
    private static string? FindUp(string dir, string? root, Func<string, string?> pick)
    {
        var d = new DirectoryInfo(dir);
        for (int i = 0; d is not null && i < 12; i++, d = d.Parent)
        {
            if (pick(d.FullName) is { } found) return found;
            if (root is not null && string.Equals(d.FullName.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) break;
        }
        return null;
    }

    /// <summary>CRLF or LF, like the neighbouring files of the same type (with none: CRLF for .NET and PowerShell, LF for the rest).</summary>
    private static string LineEnding(string dir, string ext)
    {
        try
        {
            var sibling = Directory.EnumerateFiles(dir, "*" + ext).FirstOrDefault(f => new FileInfo(f).Length > 0);
            if (sibling is not null)
            {
                var buf = new char[4096];
                using var r = new StreamReader(sibling);
                int n = r.Read(buf, 0, buf.Length);
                var s = new string(buf, 0, n);
                if (s.Contains('\n')) return s.Contains("\r\n") ? "\r\n" : "\n";
            }
        }
        catch (IOException) { }
        return ext is ".cs" or ".vb" or ".fs" or ".razor" or ".ps1" or ".bat" or ".cmd" ? "\r\n" : "\n";
    }

    private static string[] Pieces(string s) => SplitWords().Split(s).Where(p => p.Length > 0).ToArray();

    /// <summary>«user-profile», «user_profile», «userProfile» → «UserProfile».</summary>
    private static string Pascal(string s)
    {
        var ps = Pieces(Camelize(s));
        var r = string.Concat(ps.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        return r.Length == 0 ? "New" : char.IsDigit(r[0]) ? "_" + r : r;
    }

    private static string Camel(string s) { var p = Pascal(s); return char.ToLowerInvariant(p[0]) + p[1..]; }
    private static string Kebab(string s) => string.Join('-', Pieces(Camelize(s)).Select(p => p.ToLowerInvariant()));
    private static string Words(string s) { var w = string.Join(' ', Pieces(Camelize(s))); return w.Length == 0 ? s : char.ToUpperInvariant(w[0]) + w[1..]; }
    private static string Camelize(string s) => LowerUpper().Replace(s, "$1 $2");

    /// <summary>A valid name for C#, Java…: anything not a letter, digit or _ becomes _ (and it doesn't start with a digit).</summary>
    private static string Ident(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
        var r = sb.ToString();
        return r.Length == 0 ? "_" : char.IsDigit(r[0]) ? "_" + r : r;
    }

    private static string GoIdent(string s) { var r = new string(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()); return r.Length == 0 || char.IsDigit(r[0]) ? "pkg" + r : r; }

    [GeneratedRegex(@"<RootNamespace>([^<]+)</RootNamespace>")] private static partial Regex RootNs();
    [GeneratedRegex(@"^\s*package\s+(\w+)")] private static partial Regex GoPackage();
    [GeneratedRegex(@"[^A-Za-z0-9]+|\s+")] private static partial Regex SplitWords();
    [GeneratedRegex(@"([a-z0-9])([A-Z])")] private static partial Regex LowerUpper();
}
