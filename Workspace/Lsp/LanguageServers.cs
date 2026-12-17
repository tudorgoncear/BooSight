using Boo.Ai;

namespace Boo.Workspace.Lsp;

/// <summary>
/// A language server (standard LSP protocol) for smart autocompletion.
/// <paramref name="Requires"/> is the program needed to install it (npm, dotnet, go…), if it isn't Node.
/// </summary>
public sealed record LanguageServer(
    string Name,
    string[] LanguageIds,
    string Command,
    string[] Args,
    string InstallScript,
    string? Requires,
    string? RequiresHint)
{
    /// <summary>Startup options some of them need (Vue and Astro: where TypeScript is).</summary>
    public Func<string, System.Text.Json.Nodes.JsonNode?>? InitOptions { get; init; }
    /// <summary>Project-dependent arguments (Angular: where to look for TypeScript and Angular).</summary>
    public Func<string, string[]>? ArgsFor { get; init; }
    /// <summary>
    /// Runs in addition to the language's main server (Tailwind in HTML and JSX; Angular in its templates and TS):
    /// its suggestions are added and so are its errors.
    /// </summary>
    public bool Companion { get; init; }
    /// <summary>Only in projects that use it (otherwise it's neither offered nor started).</summary>
    public Func<string, bool>? AppliesTo { get; init; }
    /// <summary>Where it is, if looking for <see cref="Command"/> on the PATH isn't enough (the ones BooSight installs in its folder).</summary>
    public Func<string?>? Find { get; init; }
}

public static class LanguageServers
{
    private static string Npm(string packages) => Loc.F("npm install -g {0}", packages);

    public static readonly IReadOnlyList<LanguageServer> All =
    [
        new("csharp-ls", ["csharp"], "csharp-ls", [],
            "dotnet tool install --global csharp-ls", "dotnet", Loc.T("Needs the .NET SDK (dotnet).")),
        new("FsAutoComplete", ["fsharp"], "fsautocomplete", [],
            "dotnet tool install --global fsautocomplete", "dotnet", Loc.T("Needs the .NET SDK (dotnet).")),
        new("TypeScript", ["typescript", "typescriptreact", "javascript", "javascriptreact"], "typescript-language-server", ["--stdio"],
            Npm(Loc.T("typescript-language-server typescript")), null, null)
        {
            // Where TypeScript is: the project's or the one installed with npm -g (otherwise it doesn't start: «Could not find a valid TypeScript»).
            InitOptions = root => new System.Text.Json.Nodes.JsonObject
            {
                ["tsserver"] = new System.Text.Json.Nodes.JsonObject { ["path"] = System.IO.Path.Combine(TypeScriptLib(root), "tsserver.js") },
            },
        },
        new(Loc.T("Pyright"), ["python"], "pyright-langserver", ["--stdio"],
            Npm("pyright"), null, null),
        new("gopls", ["go"], "gopls", [],
            Loc.T("go install golang.org/x/tools/gopls@latest"), "go", Loc.T("Needs Go installed (go.dev/dl).")),
        new("rust-analyzer", ["rust"], "rust-analyzer", [],
            Loc.T("rustup component add rust-analyzer"), "rustup", Loc.T("Needs Rust installed with rustup (rustup.rs).")),
        new("clangd", ["c", "cpp"], "clangd", [],
            "winget install -e --id LLVM.LLVM --accept-source-agreements --accept-package-agreements", null, null),
        new(Loc.T("Intelephense"), ["php"], "intelephense", ["--stdio"],
            Npm("intelephense"), null, null),
        new(Loc.T("Solargraph"), ["ruby"], "solargraph", ["stdio"],
            Loc.T("gem install solargraph"), "gem", Loc.T("Needs Ruby installed (rubyinstaller.org).")),
        // Java: Eclipse JDT LS (VS Code's and others'), installed in BooSight's folder; needs Java 21.
        new("Java (JDT LS)", ["java"], "java", [],
            "if (-not (Get-Command java -ErrorAction SilentlyContinue)) { Write-Host 'Installing Java 21 (Temurin), which it needs…' -ForegroundColor Yellow; winget install -e --id EclipseAdoptium.Temurin.21.JDK --accept-source-agreements --accept-package-agreements }; " +
            "$d = Join-Path $env:LOCALAPPDATA 'BooSight\\tools\\jdtls'; New-Item -ItemType Directory -Force $d | Out-Null; " +
            "$t = Join-Path $env:TEMP 'jdtls.tar.gz'; " +
            "Invoke-WebRequest 'https://download.eclipse.org/jdtls/snapshots/jdt-language-server-latest.tar.gz' -OutFile $t; " +
            "tar -xzf $t -C $d; Remove-Item $t; Write-Host 'Java server installed.'", null, null)
        {
            Find = () => JdtlsLauncher() is not null ? ProcessRunner.FindOnPath("java") : null,
            ArgsFor = root =>
            [
                "-Declipse.application=org.eclipse.jdt.ls.core.id1", "-Dosgi.bundles.defaultStartLevel=4",
                "-Declipse.product=org.eclipse.jdt.ls.core.product", "-Xmx1G", "--add-modules=ALL-SYSTEM",
                "--add-opens", "java.base/java.util=ALL-UNNAMED", "--add-opens", "java.base/java.lang=ALL-UNNAMED",
                "-jar", JdtlsLauncher()!, "-configuration", System.IO.Path.Combine(ToolsDir, "jdtls", "config_win"),
                // Each project with its working folder (JDT LS indexes), outside the project.
                "-data", System.IO.Path.Combine(Services.AppPaths.DataDir, "jdtls-datos", Hash(root)),
            ],
        },
        // Kotlin: kotlin-language-server (fwcd), also in BooSight's folder.
        new("Kotlin", ["kotlin"], "kotlin-language-server", [],
            "if (-not (Get-Command java -ErrorAction SilentlyContinue)) { Write-Host 'Installing Java 21 (Temurin), which it needs…' -ForegroundColor Yellow; winget install -e --id EclipseAdoptium.Temurin.21.JDK --accept-source-agreements --accept-package-agreements }; " +
            "$d = Join-Path $env:LOCALAPPDATA 'BooSight\\tools\\kotlin-language-server'; New-Item -ItemType Directory -Force $d | Out-Null; " +
            "$z = Join-Path $env:TEMP 'kotlin-ls.zip'; " +
            "Invoke-WebRequest 'https://github.com/fwcd/kotlin-language-server/releases/latest/download/server.zip' -OutFile $z; " +
            "Expand-Archive -Force $z $d; Remove-Item $z; Write-Host 'Kotlin server installed.'", null, null)
        {
            Find = () =>
            {
                var bat = System.IO.Path.Combine(ToolsDir, "kotlin-language-server", "server", "bin", "kotlin-language-server.bat");
                return System.IO.File.Exists(bat) && ProcessRunner.FindOnPath("java") is not null ? bat : ProcessRunner.FindOnPath("kotlin-language-server");
            },
        },
        new("Tailwind CSS", ["html", "css", "scss", "less", "javascriptreact", "typescriptreact", "vue", "svelte", "astro", "razor", "php"],
            "tailwindcss-language-server", ["--stdio"], Npm("@tailwindcss/language-server"), null, null)
        {
            Companion = true,
            AppliesTo = root => UsesTailwind(root),
        },
        new("Angular", ["html", "typescript"], "ngserver", ["--stdio"], Npm("@angular/language-server typescript"), null, null)
        {
            Companion = true,
            AppliesTo = root => FindUpTo(root, "angular.json") is not null,
            // Where typescript and @angular/core are: the project's node_modules and npm -g's.
            ArgsFor = root =>
            {
                // Also next to ngserver itself (where npm -g left it, with its TypeScript and language-service).
                var beside = ProcessRunner.FindOnPath("ngserver") is { } ng && System.IO.Path.GetDirectoryName(ng) is { } bin
                    ? System.IO.Path.Combine(bin, "node_modules") : null;
                var probes = string.Join(",", new[] { FindUpTo(root, "angular.json"), root, beside }.Concat(GlobalNpmRoots())
                    .Where(p => p is not null && System.IO.Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase));
                return ["--stdio", "--tsProbeLocations", probes, "--ngProbeLocations", probes];
            },
        },
        new("Vue", ["vue"], "vue-language-server", ["--stdio"],
            Npm("@vue/language-server@2 typescript"), null, null)
        {
            InitOptions = root => new System.Text.Json.Nodes.JsonObject
            {
                ["typescript"] = new System.Text.Json.Nodes.JsonObject { ["tsdk"] = TypeScriptLib(root) },
                ["vue"] = new System.Text.Json.Nodes.JsonObject { ["hybridMode"] = false },
            },
        },
        new("Svelte", ["svelte"], "svelteserver", ["--stdio"],
            Npm("svelte-language-server typescript"), null, null),
        new("Astro", ["astro"], "astro-ls", ["--stdio"],
            Npm("@astrojs/language-server typescript"), null, null)
        {
            InitOptions = root => new System.Text.Json.Nodes.JsonObject
            {
                ["typescript"] = new System.Text.Json.Nodes.JsonObject { ["tsdk"] = TypeScriptLib(root) },
            },
        },
        new("Dart", ["dart"], "dart", ["language-server", "--client-id", "boosight"],
            "Write-Host 'The Dart server comes with the Dart or Flutter SDK: install Flutter (flutter.dev) and reopen BooSight.' -ForegroundColor Yellow",
            null, null),
        new("HTML", ["html"], "vscode-html-language-server", ["--stdio"],
            Npm("vscode-langservers-extracted"), null, null),
        new("CSS", ["css", "scss", "less"], "vscode-css-language-server", ["--stdio"],
            Npm("vscode-langservers-extracted"), null, null),
        new("JSON", ["json"], "vscode-json-language-server", ["--stdio"],
            Npm("vscode-langservers-extracted"), null, null),
        new("YAML", ["yaml"], "yaml-language-server", ["--stdio"],
            Npm("yaml-language-server"), null, null),
        new("Bash", ["shellscript"], "bash-language-server", ["start"],
            Npm("bash-language-server"), null, null),
    ];

    /// <summary>TypeScript's lib folder: the project's (node_modules) or the one installed with npm -g.</summary>
    public static string TypeScriptLib(string root)
    {
        var local = System.IO.Path.Combine(root, "node_modules", "typescript", "lib");
        if (System.IO.Directory.Exists(local)) return local;
        // A project with the website in a subfolder (web/, frontend/, client/…)
        try
        {
            foreach (var sub in System.IO.Directory.EnumerateDirectories(root))
            {
                var inner = System.IO.Path.Combine(sub, "node_modules", "typescript", "lib");
                if (System.IO.Directory.Exists(inner)) return inner;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        // Next to the server itself (npm -g puts it in the same folder, whether %APPDATA%\npm, nvm or another)
        if (ProcessRunner.FindOnPath("typescript-language-server") is { } exe && System.IO.Path.GetDirectoryName(exe) is { } bin)
            foreach (var c in new[] { System.IO.Path.Combine(bin, "node_modules", "typescript", "lib"),
                                      System.IO.Path.Combine(bin, "node_modules", "typescript-language-server", "node_modules", "typescript", "lib") })
                if (System.IO.Directory.Exists(c)) return c;
        // Where npm -g really installs (nvm, Volta, a changed prefix…), not just %APPDATA%\npm.
        foreach (var g in GlobalNpmRoots())
        {
            var c = System.IO.Path.Combine(g, "typescript", "lib");
            if (System.IO.Directory.Exists(c)) return c;
        }
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "typescript", "lib");
    }

    private static string[]? _npmRoots;

    /// <summary>
    /// The global node_modules folders: the one «npm root -g» reports (asked once) and the usual one, %APPDATA%\npm.
    /// With nvm or another prefix, npm installs elsewhere and TypeScript or Angular weren't found: the server didn't
    /// start and «Reinstall» never fixed it.
    /// </summary>
    public static IReadOnlyList<string> GlobalNpmRoots()
    {
        if (_npmRoots is { } cached) return cached;
        var list = new List<string>();
        try
        {
            if (ProcessRunner.FindOnPath("npm") is { } npm)
            {
                var psi = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(npm); psi.ArgumentList.Add("root"); psi.ArgumentList.Add("-g");
                psi.Environment["PATH"] = ProcessRunner.FreshPath();
                using var p = System.Diagnostics.Process.Start(psi)!;
                var output = p.StandardOutput.ReadToEndAsync();
                if (p.WaitForExit(8000) && output.Result.Trim() is { Length: > 0 } root && System.IO.Directory.Exists(root)) list.Add(root);
                else try { p.Kill(true); } catch { }
            }
        }
        catch (Exception ex) { Services.BooLog.Error("npm root -g", ex); }
        var appData = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules");
        if (System.IO.Directory.Exists(appData)) list.Add(appData);
        return _npmRoots = [.. list.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static string ToolsDir => System.IO.Path.Combine(Services.AppPaths.DataDir, "tools");

    /// <summary>JDT LS's launcher .jar (org.eclipse.equinox.launcher_*.jar), if installed.</summary>
    private static string? JdtlsLauncher()
    {
        var plugins = System.IO.Path.Combine(ToolsDir, "jdtls", "plugins");
        if (!System.IO.Directory.Exists(plugins)) return null;
        return System.IO.Directory.EnumerateFiles(plugins, "org.eclipse.equinox.launcher_*.jar").OrderDescending().FirstOrDefault();
    }

    private static string Hash(string s) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s.ToLowerInvariant())))[..16];

    /// <summary>The servers that run in addition to the main one for this language and project.</summary>
    public static IEnumerable<LanguageServer> Companions(string languageId, string root) =>
        All.Where(s => s.Companion && s.LanguageIds.Contains(languageId) && (s.AppliesTo?.Invoke(root) ?? true));

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> TailwindCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Does the project use Tailwind? (tailwind.config.* or «tailwindcss» in a package.json, up to two folders down)</summary>
    private static bool UsesTailwind(string root) => TailwindCache.GetOrAdd(root, r =>
    {
        try
        {
            var dirs = new List<string> { r };
            foreach (var d in System.IO.Directory.EnumerateDirectories(r).Where(d => !ProjectFiles.IgnoredDirs.Contains(System.IO.Path.GetFileName(d))).Take(40))
            {
                dirs.Add(d);
                dirs.AddRange(System.IO.Directory.EnumerateDirectories(d).Where(x => !ProjectFiles.IgnoredDirs.Contains(System.IO.Path.GetFileName(x))).Take(20));
            }
            foreach (var d in dirs)
            {
                if (System.IO.Directory.EnumerateFiles(d, "tailwind.config.*").Any()) return true;
                var pkg = System.IO.Path.Combine(d, "package.json");
                if (System.IO.File.Exists(pkg) && System.IO.File.ReadAllText(pkg).Contains("\"tailwindcss\"")) return true;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        return false;
    });

    /// <summary>The folder (the project or one of its subfolders, up to two levels) that has that file.</summary>
    private static string? FindUpTo(string root, string file)
    {
        try
        {
            if (System.IO.File.Exists(System.IO.Path.Combine(root, file))) return root;
            foreach (var d in System.IO.Directory.EnumerateDirectories(root).Where(d => !ProjectFiles.IgnoredDirs.Contains(System.IO.Path.GetFileName(d))))
            {
                if (System.IO.File.Exists(System.IO.Path.Combine(d, file))) return d;
                foreach (var x in System.IO.Directory.EnumerateDirectories(d).Where(x => !ProjectFiles.IgnoredDirs.Contains(System.IO.Path.GetFileName(x))).Take(20))
                    if (System.IO.File.Exists(System.IO.Path.Combine(x, file))) return x;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string? GlobalNpm() => GlobalNpmRoots().FirstOrDefault();

    public static LanguageServer? For(string languageId) => All.FirstOrDefault(s => !s.Companion && s.LanguageIds.Contains(languageId));

    public static string? Locate(LanguageServer s)
    {
        // What isn't installed is remembered for 30 s: looking it up scans the whole PATH and the registry (and it's asked while typing).
        lock (Missing)
            if (Missing.TryGetValue(s.Name, out var at) && Environment.TickCount64 - at < 30_000) return null;
        var found = s.Find is not null ? s.Find() : ProcessRunner.FindOnPath(s.Command);
        lock (Missing) { if (found is null) Missing[s.Name] = Environment.TickCount64; else Missing.Remove(s.Name); }
        return found;
    }

    private static readonly Dictionary<string, long> Missing = [];

    /// <summary>After installing something: look again right away.</summary>
    public static void ForgetMissing() { lock (Missing) Missing.Clear(); _npmRoots = null; }

    /// <summary>Install script; if it uses npm and there's no Node, installs Node first. If another requirement is missing, explains it.</summary>
    public static string InstallScript(LanguageServer s)
    {
        if (s.Requires is not null && ProcessRunner.FindOnPath(s.Requires) is null)
            return $"Write-Host '{Services.PsQuote.Escape(s.RequiresHint ?? "")} Install it and click «Install» again.' -ForegroundColor Yellow";

        if (!s.InstallScript.StartsWith("npm ", StringComparison.Ordinal) || AgentInstaller.HasNpm) return s.InstallScript;

        return "Write-Host 'First installing Node.js (this server needs it)…' -ForegroundColor Yellow; " +
               "winget install -e --id OpenJS.NodeJS.LTS --accept-source-agreements --accept-package-agreements; " +
               "$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User'); " +
               s.InstallScript;
    }
}
