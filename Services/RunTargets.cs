using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Boo.Services;

/// <summary>
/// Something runnable inside the open folder: a project with its language, its name and the command that starts it.
/// <see cref="Command"/> is for PowerShell; if null, it's a standalone page opened in BooSight's browser (<see cref="OpenFile"/>).
/// </summary>
public sealed record RunTarget(string Id, string Name, string Language, string? Framework, string Folder, string RelativeFolder,
    string? Command, string? OpenFile = null, string? ProjectFile = null, string? TargetFramework = null)
{
    /// <summary>«C# · ASP.NET Core», «TypeScript · Vite», «Python».</summary>
    public string Kind => Framework is null ? Language : $"{Language} · {Framework}";
}

/// <summary>
/// Finds what can be run in the project folder: there may be several (an API and its website, a monorepo…).
/// Looks at the files that give away each language (.csproj, package.json, pyproject.toml, Cargo.toml, go.mod, pom.xml…),
/// works out the framework and the command it's normally started with. Runs nothing.
/// </summary>
public static partial class RunTargets
{
    private const int MaxDepth = 8, MaxFolders = 3000;

    /// <summary>Folders that are never a separate project: dependencies, build output, environments, tools.</summary>
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", ".git", ".vs", ".idea", ".vscode", ".venv", "venv", "env", ".env", "__pycache__",
        "dist", "build", "out", "target", ".next", ".nuxt", ".svelte-kit", ".output", "vendor", ".gradle",
        ".dart_tool", ".claude", ".gemini", ".codex", ".boo", "coverage", ".pytest_cache", ".mypy_cache", ".turbo",
        ".angular", ".cache", "TestResults", "artifacts", "Pods", ".terraform",
    };

    public static List<RunTarget> FindAcross(string[] roots, Func<string, List<RunTarget>> find) =>
        roots.SelectMany((root, index) => find(root).Select(t => index == 0 ? t : t with
        {
            Id = root + "|" + t.Id,
            RelativeFolder = Path.Combine(Path.GetFileName(root), t.RelativeFolder)
        })).DistinctBy(t => (t.Folder, t.Command, t.OpenFile)).ToList();

    public static List<RunTarget> Find(string root)
    {
        var found = new List<RunTarget>();
        if (!Directory.Exists(root)) return found;
        int visited = 0;
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        while (queue.Count > 0 && visited++ < MaxFolders)
        {
            var (dir, depth) = queue.Dequeue();
            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            var names = new HashSet<string>(files.Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase);
            try { Detect(root, dir, files, names, found); }
            catch (Exception ex) { BooLog.Error("find what to run in " + dir, ex); }

            if (depth >= MaxDepth) continue;
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (var sub in subs.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (Skip.Contains(name) || name.StartsWith('.')) continue;
                try { if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                queue.Enqueue((sub, depth + 1));
            }
        }
        // A standalone page only if there's nothing better to run in its folder.
        found.RemoveAll(t => t.Command is null && found.Any(o => o.Command is not null && IsInside(t.Folder, o.Folder)));
        return found;
    }

    private static bool IsInside(string folder, string parent) =>
        (folder + Path.DirectorySeparatorChar).StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void Detect(string root, string dir, string[] files, HashSet<string> names, List<RunTarget> found)
    {
        var rel = Path.GetRelativePath(root, dir);
        if (rel == ".") rel = "";
        string folderName = new DirectoryInfo(dir).Name;
        void Add(string kind, string name, string lang, string? fw, string? cmd, string? open = null, string? project = null, string? framework = null) =>
            found.Add(new RunTarget($"{kind}:{rel}:{name}", name, lang, fw, dir, rel, cmd, open, project, framework));

        // ── .NET: each .csproj/.fsproj/.vbproj that is an application (not libraries or tests) ──
        foreach (var proj in files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                                              || f.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                                              || f.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)))
        {
            var xml = Read(proj);
            if (Regex.IsMatch(xml, @"<IsTestProject>\s*true|Microsoft\.NET\.Test\.Sdk|""xunit|""NUnit|""MSTest", RegexOptions.IgnoreCase)) continue;
            System.Xml.Linq.XElement? project;
            try { project = System.Xml.Linq.XDocument.Parse(xml).Root; }
            catch (System.Xml.XmlException) { continue; }
            if (project is null) continue;
            var sdk = (string?)project.Attribute("Sdk") ?? string.Join(" ", project.Elements()
                .Where(e => e.Name.LocalName == "Sdk").Select(e => (string?)e.Attribute("Name")));
            var output = project.Descendants().Where(e => e.Name.LocalName == "OutputType")
                .Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0) ?? "";
            bool web = sdk.Contains(".Web", StringComparison.OrdinalIgnoreCase) || sdk.Contains("BlazorWebAssembly", StringComparison.OrdinalIgnoreCase);
            bool worker = sdk.Contains("Worker", StringComparison.OrdinalIgnoreCase);
            bool exe = output.Equals("Exe", StringComparison.OrdinalIgnoreCase) || output.Equals("WinExe", StringComparison.OrdinalIgnoreCase);
            if (!web && !worker && !exe) continue;
            var lang = proj.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase) ? "F#" : proj.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase) ? "Visual Basic" : "C#";
            string? fw =
                sdk.Contains("BlazorWebAssembly", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(xml, @"AddInteractive|Components\.WebAssembly", RegexOptions.IgnoreCase) ? "Blazor" :
                web && (names.Contains("App.razor") || Directory.Exists(Path.Combine(dir, "Components")) || Directory.Exists(Path.Combine(dir, "Pages")) && Directory.EnumerateFiles(Path.Combine(dir, "Pages"), "*.razor").Any()) ? "Blazor" :
                web ? "ASP.NET Core" :
                worker ? "Worker" :
                Regex.IsMatch(xml, @"<UseMaui>\s*true", RegexOptions.IgnoreCase) ? "MAUI" :
                Regex.IsMatch(xml, @"<UseWPF>\s*true", RegexOptions.IgnoreCase) ? "WPF" :
                Regex.IsMatch(xml, @"<UseWindowsForms>\s*true", RegexOptions.IgnoreCase) ? "WinForms" : null;
            var name = Path.GetFileNameWithoutExtension(proj);
            // Blazor: with «dotnet watch», every change you save shows in the browser instantly (hot reload).
            // BooSight already opens the browser by itself: dotnet watch's one is turned off so there aren't two.
            // Several targets (<TargetFrameworks>): dotnet run needs one to be chosen. On Windows, the Windows one (MAUI).
            var tfms = Regex.Match(xml, @"<TargetFrameworks>([^<]+)</TargetFrameworks>", RegexOptions.IgnoreCase) is { Success: true } many
                ? many.Groups[1].Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            var tfm = tfms.FirstOrDefault(t => t.Contains("-windows", StringComparison.OrdinalIgnoreCase) && !t.Contains('$'))
                      ?? tfms.FirstOrDefault(t => !t.Contains('-') && !t.Contains('$'));
            var f = tfm is null ? "" : $" -f {tfm}";
            if (fw == "Blazor")
                Add("dotnet", name, lang, fw, $"$env:DOTNET_WATCH_SUPPRESS_LAUNCH_BROWSER='1'; $env:DOTNET_WATCH_RESTART_ON_RUDE_EDIT='1'; dotnet watch --project '{Ps(proj)}'{f}", project: proj, framework: tfm);
            else if (fw == "MAUI")
                Add("dotnet", name, lang, fw, tfm is null ? $"dotnet run --project '{Ps(proj)}'" : $"dotnet build -t:Run{f} '{Ps(proj)}'");
            else
                Add("dotnet", name, lang, fw, $"dotnet run --project '{Ps(proj)}'{f}", project: proj, framework: tfm);
        }

        // ── Node / Deno / Bun ──
        if (names.Contains("package.json"))
        {
            var json = Read(Path.Combine(dir, "package.json"));
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                var r = doc.RootElement;
                var scripts = r.TryGetProperty("scripts", out var s) && s.ValueKind == JsonValueKind.Object
                    ? s.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.OrdinalIgnoreCase) : [];
                var deps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in new[] { "dependencies", "devDependencies" })
                    if (r.TryGetProperty(key, out var d) && d.ValueKind == JsonValueKind.Object) foreach (var p in d.EnumerateObject()) deps.Add(p.Name);
                var script = new[] { "dev", "start", "serve", "develop", "preview" }.FirstOrDefault(scripts.ContainsKey);
                var main = r.TryGetProperty("main", out var m) ? m.GetString() : null;
                if (script is not null || main is not null && File.Exists(Path.Combine(dir, main)))
                {
                    var lang = names.Contains("tsconfig.json") || deps.Contains("typescript") ? "TypeScript" : "JavaScript";
                    string? fw = deps.Contains("next") ? "Next.js" : deps.Contains("nuxt") ? "Nuxt" : deps.Contains("@angular/core") ? "Angular"
                        : deps.Contains("@sveltejs/kit") ? "SvelteKit" : deps.Contains("astro") ? "Astro" : deps.Contains("@remix-run/react") ? "Remix"
                        : deps.Contains("@nestjs/core") ? "NestJS" : deps.Contains("electron") ? "Electron" : deps.Contains("expo") ? "Expo"
                        : deps.Contains("vite") && deps.Contains("react") ? "React + Vite" : deps.Contains("vite") && deps.Contains("vue") ? "Vue + Vite"
                        : deps.Contains("vite") && deps.Contains("svelte") ? "Svelte + Vite" : deps.Contains("vite") ? "Vite"
                        : deps.Contains("react-scripts") ? "React" : deps.Contains("vue") ? "Vue" : deps.Contains("express") ? "Express"
                        : deps.Contains("fastify") ? "Fastify" : deps.Contains("hono") ? "Hono" : null;
                    var pm = PackageManager(root, dir);
                    var run = script is null ? $"node '{Ps(main!)}'" : pm == "npm" ? (script is "start" ? "npm start" : $"npm run {script}") : $"{pm} {(pm == "yarn" ? "" : "run ")}{script}".Replace("  ", " ");
                    // With no dependencies installed, they're installed first (and only if that works, it starts).
                    bool installed = Directory.Exists(Path.Combine(dir, "node_modules")) || Directory.Exists(Path.Combine(root, "node_modules"));
                    var cmd = installed ? run : $"{pm} install; if ($LASTEXITCODE -eq 0) {{ {run} }}";
                    var name = r.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nn ? nn : folderName;
                    Add("node", name, lang, fw, cmd);
                }
            }
            catch (JsonException) { }
        }
        else if (names.Contains("deno.json") || names.Contains("deno.jsonc"))
        {
            var json = Read(Path.Combine(dir, names.Contains("deno.json") ? "deno.json" : "deno.jsonc"));
            var task = new[] { "dev", "start" }.FirstOrDefault(t => Regex.IsMatch(json, $@"""{t}""\s*:"));
            var entry = new[] { "main.ts", "main.js", "mod.ts", "server.ts" }.FirstOrDefault(names.Contains);
            if (task is not null || entry is not null)
                Add("deno", folderName, "TypeScript", "Deno", task is not null ? $"deno task {task}" : $"deno run -A {entry}");
        }

        // ── Python ──
        bool pyMarker = names.Contains("pyproject.toml") || names.Contains("requirements.txt") || names.Contains("setup.py") || names.Contains("Pipfile");
        var py = PythonExe(root, dir);
        // No virtual environment and a requirements.txt: .venv is created and dependencies are installed the first time.
        string pySetup = "";
        if (py == "python" && names.Contains("requirements.txt"))
        {
            pySetup = @"python -m venv .venv; & '.\.venv\Scripts\python.exe' -m pip install -r requirements.txt; if ($LASTEXITCODE -ne 0) { return }; ";
            py = @"& '.\.venv\Scripts\python.exe'";
        }
        else if (py == "python" && names.Contains("uv.lock")) py = "uv run python";
        else if (py == "python" && names.Contains("poetry.lock")) { pySetup = "poetry install; "; py = "poetry run python"; }
        void AddPy(string? fw, string cmd) => Add("python", folderName, "Python", fw, pySetup + cmd);
        if (names.Contains("manage.py"))
            AddPy("Django", $"{py} manage.py runserver");
        else
        {
            var entry = new[] { "main.py", "app.py", "run.py", "server.py", "bot.py", "__main__.py" }.FirstOrDefault(names.Contains)
                        ?? (pyMarker ? files.Where(f => f.EndsWith(".py", StringComparison.OrdinalIgnoreCase)).Select(Path.GetFileName).FirstOrDefault(f => Read(Path.Combine(dir, f!)).Contains("__main__")) : null);
            // A code folder inside a Python project (app/, src/…) isn't another project: the one above starts it.
            var parent = Path.GetDirectoryName(dir);
            bool insidePython = !pyMarker && parent is not null && dir != root
                && new[] { "requirements.txt", "pyproject.toml", "setup.py", "Pipfile", "manage.py" }.Any(f => File.Exists(Path.Combine(parent, f)));
            if (entry is not null && !insidePython && (pyMarker || dir == root || names.Count(n => n.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) > 0))
            {
                var code = Read(Path.Combine(dir, entry));
                var module = Path.GetFileNameWithoutExtension(entry);
                var fastApi = Regex.Match(code, @"(\w+)\s*=\s*FastAPI\(");
                var flask = Regex.Match(code, @"(\w+)\s*=\s*Flask\(");
                if (fastApi.Success) AddPy("FastAPI", $"{py} -m uvicorn {module}:{fastApi.Groups[1].Value} --reload");
                else if (flask.Success) AddPy("Flask", $"{py} -m flask --app {module} run --debug");
                else if (Regex.IsMatch(code, @"^\s*import streamlit|^\s*from streamlit", RegexOptions.Multiline)) AddPy("Streamlit", $"{py} -m streamlit run {entry}");
                else if (Regex.IsMatch(code, @"^\s*import gradio|^\s*from gradio", RegexOptions.Multiline)) AddPy("Gradio", $"{py} {entry}");
                else AddPy(null, $"{py} {entry}");
            }
            else if (pyMarker)
            {
                // The app inside a package: app/main.py, src/main.py… (uvicorn app.main:app)
                foreach (var pkg in new[] { "app", "src", "api", "backend" })
                    foreach (var file in new[] { "main.py", "app.py", "server.py" })
                    {
                        var path = Path.Combine(dir, pkg, file);
                        if (!File.Exists(path)) continue;
                        var code = Read(path);
                        var module = $"{pkg}.{Path.GetFileNameWithoutExtension(file)}";
                        if (Regex.Match(code, @"(\w+)\s*=\s*FastAPI\(") is { Success: true } fa) { AddPy("FastAPI", $"{py} -m uvicorn {module}:{fa.Groups[1].Value} --reload"); goto pyDone; }
                        if (Regex.Match(code, @"(\w+)\s*=\s*Flask\(") is { Success: true } fl) { AddPy("Flask", $"{py} -m flask --app {module} run --debug"); goto pyDone; }
                        if (code.Contains("__main__")) { AddPy(null, $"{py} -m {module}"); goto pyDone; }
                    }
                pyDone:;
            }
        }

        // ── Rust, Go ──
        if (names.Contains("Cargo.toml") && (File.Exists(Path.Combine(dir, "src", "main.rs")) || Read(Path.Combine(dir, "Cargo.toml")).Contains("[[bin]]")))
            Add("rust", CargoName(dir) ?? folderName, "Rust", null, "cargo run");
        if (names.Contains("go.mod"))
        {
            if (names.Contains("main.go")) Add("go", folderName, "Go", null, "go run .");
            else if (Directory.Exists(Path.Combine(dir, "cmd")))
                foreach (var c in Directory.GetDirectories(Path.Combine(dir, "cmd")).Where(c => File.Exists(Path.Combine(c, "main.go"))))
                    Add("go", Path.GetFileName(c), "Go", null, $"go run ./cmd/{Path.GetFileName(c)}");
        }

        // ── Java / Kotlin ──
        if (names.Contains("pom.xml"))
        {
            var pom = Read(Path.Combine(dir, "pom.xml"));
            var mvn = names.Contains("mvnw.cmd") ? @".\mvnw.cmd" : "mvn";
            bool spring = pom.Contains("spring-boot", StringComparison.OrdinalIgnoreCase);
            var lang = Directory.Exists(Path.Combine(dir, "src", "main", "kotlin")) ? "Kotlin" : "Java";
            var main = Regex.Match(pom, @"<(?:mainClass|exec\.mainClass)>\s*([\w.$]+)\s*</", RegexOptions.IgnoreCase) is { Success: true } mc ? mc.Groups[1].Value : null;
            if (mvn == "mvn" && Ai.ProcessRunner.FindOnPath("mvn") is null && !spring && lang == "Java" && main is not null
                && Ai.ProcessRunner.FindOnPath("javac") is not null && Directory.Exists(Path.Combine(dir, "src", "main", "java")))
                // No Maven, but there's a JDK: a project without dependencies is compiled and run with javac/java directly.
                Add("java", folderName, lang, "javac",
                    "$src = @(Get-ChildItem src\\main\\java -Recurse -File -Filter *.java | ForEach-Object { $_.FullName }); " +
                    $"javac -d target\\classes $src; if ($LASTEXITCODE -eq 0) {{ java -cp target\\classes {main} }}");
            else if (mvn == "mvn" && Ai.ProcessRunner.FindOnPath("mvn") is null)
                Add("java", folderName, lang, spring ? "Spring Boot" : "Maven",
                    $"Write-Host '{Ps(Loc.T("Maven isn't installed (the “mvn” command). Install it from maven.apache.org, or add the Maven wrapper (mvnw.cmd) to the project, and run it again."))}' -ForegroundColor Yellow");
            else
                Add("java", folderName, lang, spring ? "Spring Boot" : "Maven", spring ? $"{mvn} spring-boot:run" : $"{mvn} -q compile exec:java");
        }
        else if (names.Contains("build.gradle") || names.Contains("build.gradle.kts"))
        {
            var gradleFile = names.Contains("build.gradle.kts") ? "build.gradle.kts" : "build.gradle";
            var g = Read(Path.Combine(dir, gradleFile));
            if (!g.Contains("com.android", StringComparison.OrdinalIgnoreCase))
            {
                var gradle = names.Contains("gradlew.bat") ? @".\gradlew.bat" : "gradle";
                bool spring = g.Contains("org.springframework.boot", StringComparison.OrdinalIgnoreCase);
                var lang = g.Contains("kotlin", StringComparison.OrdinalIgnoreCase) ? "Kotlin" : "Java";
                if (spring || g.Contains("application", StringComparison.OrdinalIgnoreCase))
                    Add("java", folderName, lang, spring ? "Spring Boot" : "Gradle", spring ? $"{gradle} bootRun" : $"{gradle} run");
            }
        }

        // ── PHP, Ruby, Dart ──
        // PHP dependencies not installed (no vendor/): composer install first. Laravel without .env: copy the example and generate the key.
        string phpSetup = names.Contains("composer.json") && !Directory.Exists(Path.Combine(dir, "vendor")) ? "composer install; if ($LASTEXITCODE -ne 0) { return }; " : "";
        if (names.Contains("artisan"))
        {
            var env = !names.Contains(".env") && names.Contains(".env.example") ? "Copy-Item .env.example .env; php artisan key:generate; " : "";
            Add("php", folderName, "PHP", "Laravel", phpSetup + env + "php artisan serve");
        }
        else if (names.Contains("composer.json") || names.Contains("index.php"))
        {
            if (File.Exists(Path.Combine(dir, "public", "index.php"))) Add("php", folderName, "PHP", null, phpSetup + "php -S localhost:8000 -t public");
            else if (names.Contains("index.php")) Add("php", folderName, "PHP", null, phpSetup + "php -S localhost:8000");
        }
        if (names.Contains("Gemfile"))
        {
            // bundle check says if any gem is missing; if so, bundle install.
            const string bundle = "bundle check *> $null; if ($LASTEXITCODE -ne 0) { bundle install; if ($LASTEXITCODE -ne 0) { return } }; ";
            if (File.Exists(Path.Combine(dir, "bin", "rails"))) Add("ruby", folderName, "Ruby", "Rails", bundle + "ruby bin/rails server");
            else if (names.Contains("config.ru")) Add("ruby", folderName, "Ruby", "Rack", bundle + "bundle exec rackup");
        }
        if (names.Contains("mix.exs"))
        {
            var mix = Read(Path.Combine(dir, "mix.exs"));
            if (mix.Contains(":phoenix")) Add("elixir", folderName, "Elixir", "Phoenix", "mix deps.get; if ($LASTEXITCODE -eq 0) { mix phx.server }");
            else if (Directory.Exists(Path.Combine(dir, "lib"))) Add("elixir", folderName, "Elixir", null, "mix deps.get; if ($LASTEXITCODE -eq 0) { mix run --no-halt }");
        }
        if (names.Contains("Package.swift") && Read(Path.Combine(dir, "Package.swift")).Contains("executable", StringComparison.OrdinalIgnoreCase))
            Add("swift", folderName, "Swift", null, "swift run");
        // C/C++ with CMake (only the top-level CMakeLists.txt): configure, build and run the output.
        if (names.Contains("CMakeLists.txt") && !File.Exists(Path.Combine(Path.GetDirectoryName(dir) ?? dir, "CMakeLists.txt")))
        {
            var cm = Read(Path.Combine(dir, "CMakeLists.txt"));
            var exe = Regex.Match(cm, @"add_executable\(\s*([\$\{\}\w\-]+)", RegexOptions.IgnoreCase) is { Success: true } e ? e.Groups[1].Value : null;
            var proj = Regex.Match(cm, @"project\(\s*([\w\-]+)", RegexOptions.IgnoreCase) is { Success: true } pm ? pm.Groups[1].Value : folderName;
            if (exe is not null)
            {
                exe = exe.Replace("${PROJECT_NAME}", proj);
                // C or C++: what the project declares (LANGUAGES C) or, failing that, its sources
                bool isC = Regex.IsMatch(cm, @"LANGUAGES\s+C\b(?!XX)", RegexOptions.IgnoreCase)
                           || (!Regex.IsMatch(cm, @"\.(cpp|cc|cxx)\b", RegexOptions.IgnoreCase) && Regex.IsMatch(cm, @"\.c\b"));
                var lang = isC ? "C" : "C++";
                var compiler = isC ? (Ai.ProcessRunner.FindOnPath("gcc") is not null ? "gcc" : Ai.ProcessRunner.FindOnPath("clang") is not null ? "clang" : null)
                                   : (Ai.ProcessRunner.FindOnPath("g++") is not null ? "g++" : Ai.ProcessRunner.FindOnPath("clang++") is not null ? "clang++" : null);
                if (Ai.ProcessRunner.FindOnPath("cmake") is null && compiler is not null)
                {
                    // No CMake, but there's a compiler (MinGW, Clang): the sources are built directly, so it still runs.
                    var ext = isC ? "*.c" : "*.cpp, *.cc, *.cxx";
                    Add("cmake", exe, lang, compiler,
                        $"New-Item -ItemType Directory -Force build | Out-Null; $src = @(Get-ChildItem -Recurse -File -Include {ext} -Exclude build | " +
                        $"Where-Object {{ $_.FullName -notlike '*\\build\\*' }} | ForEach-Object {{ $_.FullName }}); " +
                        $"{compiler} $src -o 'build\\{Ps(exe)}.exe'; if ($LASTEXITCODE -eq 0) {{ & '.\\build\\{Ps(exe)}.exe' }}");
                }
                else
                    Add("cmake", exe, lang, "CMake",
                        // Without CMake (or a compiler), one clear sentence instead of PowerShell's error
                        $"if (-not (Get-Command cmake -ErrorAction SilentlyContinue)) {{ Write-Host '{Ps(Loc.T("CMake isn't installed, and neither is a C/C++ compiler (gcc or clang). Install one of them (for example, Visual Studio Build Tools or MSYS2 with MinGW) and run it again."))}' -ForegroundColor Yellow; return }}; " +
                        $"cmake -S . -B build; if ($LASTEXITCODE -ne 0) {{ return }}; cmake --build build; if ($LASTEXITCODE -ne 0) {{ return }}; " +
                        $"$exe = Get-ChildItem build -Recurse -Filter '{Ps(exe)}.exe' | Select-Object -First 1; if ($exe) {{ & $exe.FullName }} else {{ Write-Host 'Can''t find {Ps(exe)}.exe in build' }}");
            }
        }
        if (names.Contains("pubspec.yaml"))
        {
            bool flutter = Read(Path.Combine(dir, "pubspec.yaml")).Contains("flutter:", StringComparison.OrdinalIgnoreCase);
            if (flutter || File.Exists(Path.Combine(dir, "bin", folderName + ".dart")) || Directory.Exists(Path.Combine(dir, "bin")))
                Add("dart", folderName, "Dart", flutter ? "Flutter" : null, flutter ? "flutter run" : "dart run");
        }

        // A standalone program with an entry point, without interfering with CMake or MSBuild.
        if (dir == root && !names.Contains("CMakeLists.txt") && !names.Contains("Makefile")
            && !files.Any(f => f.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)))
        {
            var sources = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".cpp" or ".cc" or ".cxx" or ".c").ToArray();
            if (sources.Length == 1 && Regex.IsMatch(Read(sources[0]), @"(?m)^\s*(?:int|auto|signed)\s+main\s*\("))
            {
                bool cpp = !sources[0].EndsWith(".c", StringComparison.OrdinalIgnoreCase);
                var compiler = cpp ? "g++" : "gcc";
                var source = Ps(Path.GetFileName(sources[0]));
                Add("native", folderName, cpp ? "C++" : "C", compiler,
                    $"$out = Join-Path $env:TEMP ([guid]::NewGuid().ToString() + '.exe'); " +
                    $"try {{ {compiler} '.\\{source}' -o $out; if ($LASTEXITCODE -eq 0) {{ & $out }} }} " +
                    "finally { Remove-Item -LiteralPath $out -ErrorAction SilentlyContinue }");
            }
        }

        // ── A standalone website (plain HTML): opened in BooSight's browser ──
        if (found.All(t => !t.Folder.Equals(dir, StringComparison.OrdinalIgnoreCase)))
        {
            var html = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".html" or ".htm").ToArray();
            var start = new[] { "index.html", "index.htm", "inicio.html", "home.html", "default.htm", "default.html" }
                .FirstOrDefault(names.Contains);
            if (start == null && dir == root && html.Length == 1) start = Path.GetFileName(html[0]);
            if (start != null) Add("html", folderName, "HTML", null, null, Path.Combine(dir, start));
        }
    }

    /// <summary>npm, pnpm, yarn or bun, depending on the lock file (in the folder or one above, up to the project root).</summary>
    private static string PackageManager(string root, string dir)
    {
        for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "pnpm-lock.yaml"))) return "pnpm";
            if (File.Exists(Path.Combine(d.FullName, "yarn.lock"))) return "yarn";
            if (File.Exists(Path.Combine(d.FullName, "bun.lockb")) || File.Exists(Path.Combine(d.FullName, "bun.lock"))) return "bun";
            if (File.Exists(Path.Combine(d.FullName, "package-lock.json"))) return "npm";
            if (d.FullName.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
        }
        return "npm";
    }

    /// <summary>The project's virtual environment Python if there is one (.venv or venv), otherwise the system one.</summary>
    private static string PythonExe(string root, string dir)
    {
        foreach (var d in new[] { dir, root })
            foreach (var v in new[] { ".venv", "venv", "env" })
            {
                var exe = Path.Combine(d, v, "Scripts", "python.exe");
                if (File.Exists(exe)) return $"& '{Ps(exe)}'";
            }
        return "python";
    }

    private static string? CargoName(string dir) =>
        Regex.Match(Read(Path.Combine(dir, "Cargo.toml")), @"^\s*name\s*=\s*""([^""]+)""", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null;

    private static string Read(string file)
    {
        try { var fi = new FileInfo(file); return fi.Length > 400_000 ? "" : File.ReadAllText(file); }
        catch { return ""; }
    }

    /// <summary>To put a path in PowerShell single quotes.</summary>
    private static string Ps(string s) => s.Replace("'", "''");
}
