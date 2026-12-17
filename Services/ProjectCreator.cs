using System.IO;
using Boo.Ai;

namespace Boo.Services;

/// <summary>A template for creating a new project.</summary>
/// <param name="Requires">Program that's needed («dotnet», «npm») or null if nothing is needed.</param>
/// <param name="SampleFile">A typical file of the template: the card's icon comes from it (the same as in the tree).</param>
public sealed record ProjectTemplate(string Key, string Name, string Description, string? Requires, string SampleFile, string Keywords = "")
{
    public string IconKind => Workspace.FileIcons.KindFor(SampleFile);
    // The same icon as its files in the explorer: a sheet in the language's colour with «C#», «TS», «Py», «Rs»…
    public string? FileAbbr => Workspace.FileIcons.AbbrFor(SampleFile);
    public bool HasFileAbbr => FileAbbr is not null;
    public System.Windows.Media.Brush? IconTint => Themes.ThemeManager.TintBrush(Workspace.FileIcons.TintFor(SampleFile));
    public bool HasIconTint => IconTint is not null;

    /// <summary>What needs installing, said for humans («Rust», «Node.js»…).</summary>
    public string? RequiresName => Requires switch
    {
        null => null,
        "cargo" => "Rust",
        "npm" => "Node.js",
        "dotnet" => ".NET SDK",
        "python" => "Python",
        "javac" => Loc.T("Java (JDK)"),
        "cc" => Loc.T("a C/C++ compiler"),
        var r => r,
    };

    /// <summary>
    /// Without it the project can't even be created (cargo, npm and dotnet generate it). The rest are only needed to run
    /// it: the project can be created now and the program installed later.
    /// </summary>
    public bool NeededToCreate => Requires is "cargo" or "npm" or "dotnet";

    /// <summary>Its winget package, to install it with one click (null if unknown).</summary>
    public string? InstallId => Requires switch
    {
        "cargo" => "Rustlang.Rustup",
        "npm" => "OpenJS.NodeJS.LTS",
        "dotnet" => "Microsoft.DotNet.SDK.10",
        "python" => "Python.Python.3.14",
        "javac" => "EclipseAdoptium.Temurin.21.JDK",
        "cc" => "BrechtSanders.WinLibs.POSIX.UCRT", // GCC + MinGW-w64, standalone: no Visual Studio needed
        _ => null,
    };

    /// <summary>Does it match the search? Every word must be in the name, the description or the keywords.</summary>
    public bool Matches(string query)
    {
        var haystack = $"{Name} {Description} {Keywords} {Requires}";
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(w => haystack.Contains(w, StringComparison.CurrentCultureIgnoreCase));
    }
}

/// <summary>
/// Creates new projects from BooSight: the folder, the template (with the official tools: «dotnet new»,
/// «npm create vite»…), the git repository if requested and the connection to BooSight (CLAUDE.md, AGENTS.md, .mcp.json).
/// </summary>
public static class ProjectCreator
{
    /// <summary>Templates, most used first (the first 6 show without clicking «See more»).</summary>
    public static readonly IReadOnlyList<ProjectTemplate> Templates =
    [
        new("console", Loc.T(".NET console"), Loc.T("C# console program, with its solution (.slnx)."), "dotnet", "Program.cs",
            Loc.T("c# csharp dotnet net console terminal cli consola")),
        new("webapi", Loc.T("ASP.NET Core web API"), Loc.T("C# REST API with ASP.NET Core, with its solution."), "dotnet", "Program.cs",
            Loc.T("c# csharp dotnet net api rest web backend server servidor aspnet")),
        new("react", "React + Vite", Loc.T("Website with React, TypeScript and Vite, with the dependencies installed."), "npm", "App.tsx",
            Loc.T("web frontend javascript typescript js ts node spa")),
        new("python", Loc.T("Python"), Loc.T("main.py, requirements.txt and README, ready for a virtual environment."), "python", "main.py",
            Loc.T("py script data datos ai ia ml")),
        new("blazor", Loc.T("Blazor Web App"), Loc.T("Interactive C# web application with Blazor, with its solution."), "dotnet", "App.razor",
            Loc.T("c# csharp dotnet net web frontend razor")),
        new("empty", Loc.T("Empty folder"), Loc.T("Just the folder, with a README. To start from scratch or ask the AI for everything."), null, "README.md",
            Loc.T("empty blank nothing start scratch vacío vacio nada empezar cero")),
        new("wpf", Loc.T("WPF application"), Loc.T("Windows desktop program in C# with WPF, with its solution."), "dotnet", "MainWindow.xaml",
            Loc.T("c# csharp dotnet net desktop windows xaml window escritorio ventana")),
        new("classlib", Loc.T(".NET class library"), Loc.T("A C# library to use from other projects."), "dotnet", "Class1.cs",
            Loc.T("c# csharp dotnet net library dll package nuget librería libreria paquete")),
        new("c", "C", Loc.T("main.c with CMake: builds with Visual Studio, MinGW or Clang."), "cc", "main.c",
            Loc.T("cmake gcc clang msvc native nativo")),
        new("cpp", "C++", Loc.T("main.cpp with CMake (C++20): builds with Visual Studio, MinGW or Clang."), "cc", "main.cpp",
            Loc.T("cpp c++ cmake gcc clang msvc native nativo")),
        new("rust", Loc.T("Rust"), Loc.T("Cargo project with src/main.rs, ready for “cargo run”."), "cargo", "main.rs",
            Loc.T("cargo rs native nativo")),
        new("java", Loc.T("Java"), Loc.T("Maven project (Java 21) with its main class, ready for “mvn package”."), "javac", "App.java",
            Loc.T("maven jdk jvm")),
    ];

    /// <summary>The name turned into an identifier (for CMake, the Rust crate and the Java package): «My-App.2» → «my_app_2».</summary>
    private static string Identifier(string name)
    {
        var id = new string(name.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_').ToArray()).Trim('_');
        return id.Length == 0 ? "app" : char.IsDigit(id[0]) ? "app_" + id : id;
    }

    /// <summary>Is what the template needs installed?</summary>
    public static bool IsAvailable(ProjectTemplate t) => t.Requires switch
    {
        null => true,
        // a compiler of any family: MinGW/WinLibs, LLVM or Visual Studio's
        "cc" => new[] { "gcc", "g++", "clang", "clang++", "cl" }.Any(c => ProcessRunner.FindOnPath(c) is not null),
        "python" => HasPython(),
        // dotnet.exe is also there with only the runtime: creating projects needs an SDK
        "dotnet" => ProcessRunner.FindOnPath("dotnet") is { } dn && Path.GetDirectoryName(dn) is { } home
                    && Directory.Exists(Path.Combine(home, "sdk")) && Directory.EnumerateDirectories(Path.Combine(home, "sdk")).Any(),
        var exe => ProcessRunner.FindOnPath(exe) is not null,
    };

    private static bool? _hasPython;

    /// <summary>
    /// Is there a real Python? Windows ships a «python» shortcut that only offers the Microsoft Store (in WindowsApps,
    /// like the Python install manager's real one): when that's the one found, it's asked for its version.
    /// </summary>
    private static bool HasPython()
    {
        if (_hasPython is { } known) return known;
        foreach (var exe in new[] { "python", "py" }.Select(ProcessRunner.FindOnPath).OfType<string>())
        {
            if (!exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return (_hasPython = true).Value;
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--version")
                    { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
                if (p is null) continue;
                var said = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } continue; }
                if (p.ExitCode == 0 && said.TrimStart().StartsWith("Python ", StringComparison.Ordinal)) return (_hasPython = true).Value;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
        return false; // not cached: it may get installed while BooSight is open
    }

    /// <summary>A valid name for a folder and a project: letters, digits, «-», «_» and «.»; no leading or trailing spaces.</summary>
    public static string? ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Loc.T("Give it a name.");
        if (name != name.Trim()) return Loc.T("No spaces at the start or end.");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(' ')) return Loc.T("Only letters, numbers, “-”, “_” and “.” (no spaces).");
        if (char.IsDigit(name[0])) return Loc.T("It can't start with a number (.NET projects don't allow it).");
        return null;
    }

    /// <summary>Creates the project and returns its folder. <paramref name="log"/> receives what happens, line by line.</summary>
    public static async Task<string> CreateAsync(ProjectTemplate template, string name, string parentDir, bool git, bool connectToBoo,
        AppSettings settings, Action<string> log, CancellationToken ct)
    {
        var target = Path.Combine(parentDir, name);
        bool existed = Directory.Exists(target);
        try
        {
            var folder = await CreateCoreAsync(template, name, parentDir, git, connectToBoo, settings, log, ct);
            ProjectTrust.Trust(folder); // made here, from BooSight's own templates
            return folder;
        }
        catch
        {
            // Cancelled or failed: remove the half-made folder we created (otherwise retrying with the same name
            // said «a folder with files in it already exists»). One that already existed isn't touched.
            if (!existed && Directory.Exists(target)) { try { Directory.Delete(target, recursive: true); } catch { } }
            throw;
        }
    }

    private static async Task<string> CreateCoreAsync(ProjectTemplate template, string name, string parentDir, bool git, bool connectToBoo,
        AppSettings settings, Action<string> log, CancellationToken ct)
    {
        var folder = Path.Combine(parentDir, name);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new InvalidOperationException(Loc.F("There's already a folder “{0}” with things in it in {1}.", name, parentDir));
        Directory.CreateDirectory(parentDir);

        switch (template.Key)
        {
            case "empty":
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, "README.md"), $"# {name}\n", ct);
                break;

            case "python":
                Directory.CreateDirectory(folder);
                await File.WriteAllTextAsync(Path.Combine(folder, "main.py"),
                    Loc.T("def main() -> None:\n    print(\"Hello from ") + name + "\")\n\n\nif __name__ == \"__main__\":\n    main()\n", ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "requirements.txt"), "", ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "README.md"),
                    $"# {name}\n\n```powershell\npython -m venv .venv\n.venv\\Scripts\\Activate.ps1\npip install -r requirements.txt\npython main.py\n```\n", ct);
                if (git) await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), ".venv/\n__pycache__/\n*.pyc\n.env\n", ct);
                break;

            case "c" or "cpp":
            {
                bool cpp = template.Key == "cpp";
                var id = Identifier(name);
                var source = cpp ? "main.cpp" : "main.c";
                Directory.CreateDirectory(Path.Combine(folder, "src"));
                await File.WriteAllTextAsync(Path.Combine(folder, "src", source), cpp
                    ? $"#include <iostream>\n\nint main()\n{{\n    std::cout << \"Hola desde {name}\\n\";\n    return 0;\n}}\n"
                    : $"#include <stdio.h>\n\nint main(void)\n{{\n    printf(\"Hola desde {name}\\n\");\n    return 0;\n}}\n", ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "CMakeLists.txt"), cpp
                    ? Loc.F("cmake_minimum_required(VERSION 3.20)\nproject({0} LANGUAGES CXX)\n\nset(CMAKE_CXX_STANDARD 20)\nset(CMAKE_CXX_STANDARD_REQUIRED ON)\n\nadd_executable({1} src/main.cpp)\n", id, id)
                    : Loc.F("cmake_minimum_required(VERSION 3.20)\nproject({0} LANGUAGES C)\n\nset(CMAKE_C_STANDARD 17)\nset(CMAKE_C_STANDARD_REQUIRED ON)\n\nadd_executable({1} src/main.c)\n", id, id), ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "README.md"),
                    $"# {name}\n\n```powershell\ncmake -S . -B build\ncmake --build build\n.\\build\\Debug\\{id}.exe   # with Visual Studio (with MinGW: .\\build\\{id}.exe)\n```\n", ct);
                if (git) await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "build/\nout/\n*.o\n*.obj\n*.exe\n*.pdb\n.vs/\n", ct);
                break;
            }

            case "rust":
            {
                var cargo = ProcessRunner.FindOnPath("cargo") ?? throw new InvalidOperationException(Loc.T("Rust (cargo) is missing. Install it from rustup.rs."));
                log(Loc.T("Creating the project with Cargo…"));
                // No git of its own: if requested, BooSight creates it at the end (the same for every template).
                await Run(cargo, ["new", folder, "--name", Identifier(name), "--vcs", "none"], parentDir, log, ct);
                if (git) await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "/target\n", ct);
                break;
            }

            case "java":
            {
                var pkg = Identifier(name);
                var srcDir = Path.Combine(folder, "src", "main", "java", pkg);
                Directory.CreateDirectory(srcDir);
                Directory.CreateDirectory(Path.Combine(folder, "src", "test", "java", pkg));
                await File.WriteAllTextAsync(Path.Combine(srcDir, "App.java"),
                    Loc.F("package {0};\n\npublic class App {{\n    public static void main(String[] args) {{\n        System.out.println(\"Hello from {1}\");\n    }}\n}}\n", pkg, name), ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "pom.xml"), $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <project xmlns="http://maven.apache.org/POM/4.0.0"
                             xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                             xsi:schemaLocation="http://maven.apache.org/POM/4.0.0 https://maven.apache.org/xsd/maven-4.0.0.xsd">
                      <modelVersion>4.0.0</modelVersion>
                      <groupId>{pkg}</groupId>
                      <artifactId>{pkg}</artifactId>
                      <version>1.0.0</version>
                      <packaging>jar</packaging>

                      <properties>
                        <maven.compiler.release>21</maven.compiler.release>
                        <project.build.sourceEncoding>UTF-8</project.build.sourceEncoding>
                      </properties>

                      <build>
                        <plugins>
                          <plugin>
                            <groupId>org.apache.maven.plugins</groupId>
                            <artifactId>maven-jar-plugin</artifactId>
                            <version>3.4.2</version>
                            <configuration>
                              <archive>
                                <manifest>
                                  <mainClass>{pkg}.App</mainClass>
                                </manifest>
                              </archive>
                            </configuration>
                          </plugin>
                        </plugins>
                      </build>
                    </project>

                    """, ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "README.md"),
                    $"# {name}\n\n```powershell\nmvn package\njava -jar target\\{pkg}-1.0.0.jar\n\n# without Maven (JDK 21):\njava src\\main\\java\\{pkg}\\App.java\n```\n", ct);
                if (git) await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), "target/\n*.class\n.idea/\n*.iml\n", ct);
                break;
            }

            case "react":
            {
                var npm = ProcessRunner.FindOnPath("npm") ?? throw new InvalidOperationException(Loc.T("Node.js (npm) is missing. Install it from “Agents…” or nodejs.org."));
                log(Loc.T("Creating the website with Vite…"));
                await Run(npm, ["create", "vite@latest", name, "--", "--template", "react-ts", "--no-interactive"], parentDir, log, ct);
                // npm doesn't say how much is left: count what it has already downloaded (packages, size) and the elapsed time.
                log(Loc.T("Installing the dependencies (npm install)…"));
                using (var watch = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var counting = Honest.WatchFolderAsync(Path.Combine(folder, "node_modules"),
                        (items, bytes, took) => log(Loc.F("Installing the dependencies (npm install) · {0} packages · {1} · {2}", items, Honest.Size(bytes), Honest.Elapsed(took))),
                        watch.Token);
                    try { await Run(npm, ["install"], folder, _ => { }, ct); }
                    finally { watch.Cancel(); await counting; }
                }
                break;
            }

            default: // plantillas .NET
            {
                var dotnet = ProcessRunner.FindOnPath("dotnet") ?? throw new InvalidOperationException(Loc.T("The .NET SDK (dotnet) is missing."));
                Directory.CreateDirectory(folder);
                log(Loc.T("Creating the solution…"));
                await Run(dotnet, ["new", "sln", "-n", name, "-o", folder], folder, log, ct);
                log(Loc.F("Creating the project ({0})…", template.Name));
                var projectDir = Path.Combine(folder, "src", name);
                await Run(dotnet, ["new", template.Key, "-n", name, "-o", projectDir], folder, log, ct);
                await Run(dotnet, ["sln", "add", projectDir], folder, log, ct);
                if (git) await Run(dotnet, ["new", "gitignore", "-o", folder], folder, log, ct);
                await File.WriteAllTextAsync(Path.Combine(folder, "README.md"), $"# {name}\n\n```powershell\ndotnet build\ndotnet run --project src/{name}\n```\n", ct);
                break;
            }
        }

        if (git && ProcessRunner.FindOnPath("git") is { } gitExe)
        {
            log(Loc.T("Creating the git repository…"));
            await Run(gitExe, ["init"], folder, log, ct);
        }

        if (connectToBoo)
        {
            log("Conectando a BooSight (CLAUDE.md, AGENTS.md, .mcp.json)…");
            ProjectConnector.Connect(folder, settings);
        }

        log(Loc.T("Done."));
        return folder;
    }

    private static async Task Run(string exe, string[] args, string cwd, Action<string> log, CancellationToken ct)
    {
        var (exit, stderr) = await ProcessRunner.RunAsync(exe, args, cwd, "", log, ct);
        if (exit != 0)
            throw new InvalidOperationException(Loc.F("“{0} {1}” failed (code {2}).\n{3}", Path.GetFileNameWithoutExtension(exe), string.Join(' ', args), exit, stderr));
    }
}
