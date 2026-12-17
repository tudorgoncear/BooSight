using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Boo.Services;

namespace Boo.Workspace;

/// <summary>What's in boo-espacio.json: the workspace name and its projects (paths relative to the workspace folder).</summary>
public sealed class SpaceFile
{
    public string Name { get; set; } = "";
    public List<string> Folders { get; set; } = [];
}

/// <summary>
/// A BooSight workspace: a special project grouping several projects of the same system (microservices, front end, gateway…).
/// It's its own folder (e.g. Projects\Shop-Workspace) with boo-espacio.json (which projects go in), the system map
/// in CLAUDE.md / AGENTS.md (what each project is and how they talk) and the connection to BooSight. The AI works from there
/// and can read and edit in all the projects. It can be committed to git to share the map with the team.
/// </summary>
public static class ProjectSpace
{
    public const string FileName = "boosight-espacio.json";
    private const string OldFileName = "boo-espacio.json"; // from when the app was called Boo

    /// <summary>The workspace file; if only the pre-rename one exists, it's renamed.</summary>
    private static string SpaceFile(string root)
    {
        var path = Path.Combine(root, FileName);
        var old = Path.Combine(root, OldFileName);
        try { if (!File.Exists(path) && File.Exists(old)) File.Move(old, path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return old; }
        return path;
    }
    private const string MapStart = "<!-- espacio:start -->";
    private const string MapEnd = "<!-- espacio:end -->";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool IsSpace(string root) => File.Exists(SpaceFile(root));

    /// <summary>The workspace's projects with their full path (those that no longer exist are skipped).</summary>
    public static List<string> Folders(string root)
    {
        try
        {
            var data = JsonSerializer.Deserialize<SpaceFile>(File.ReadAllText(SpaceFile(root)), Json);
            return (data?.Folders ?? [])
                .Select(f => Path.GetFullPath(Path.Combine(root, f)).TrimEnd(Path.DirectorySeparatorChar))
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>The workspace's projects that can't be found right now (an external drive, a network folder): they stay in the list.</summary>
    public static List<string> MissingFolders(string root)
    {
        try
        {
            var data = JsonSerializer.Deserialize<SpaceFile>(File.ReadAllText(SpaceFile(root)), Json);
            return (data?.Folders ?? [])
                .Select(f => Path.GetFullPath(Path.Combine(root, f)).TrimEnd(Path.DirectorySeparatorChar))
                .Where(f => !Directory.Exists(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or ArgumentException) { return []; }
    }

    /// <summary>Saves the project list (relative if on the same drive: that way the folder can be shared).</summary>
    public static void SaveFolders(string root, IEnumerable<string> folders)
    {
        // The ones that can't be found today aren't dropped from the workspace when adding or removing another.
        var all = folders.Concat(MissingFolders(root)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var data = new SpaceFile
        {
            Name = new DirectoryInfo(root).Name,
            Folders = all.Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).ToList(),
        };
        File.WriteAllText(SpaceFile(root), JsonSerializer.Serialize(data, Json));
        WriteMap(root, folders.ToList());
    }

    /// <summary>Creates the workspace and returns its folder.</summary>
    public static string Create(string name, string location, IReadOnlyList<string> folders, AppSettings settings)
    {
        var dir = Path.Combine(location, name);
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
            throw new InvalidOperationException(Loc.F("The folder {0} already exists and isn't empty. Choose another name.", dir));
        Directory.CreateDirectory(dir);
        SaveFolders(dir, folders);
        ProjectConnector.Connect(dir, settings); // BooSight's block below the map, .mcp.json…
        return dir;
    }

    // ───── The system map (CLAUDE.md / AGENTS.md / GEMINI.md) ─────

    /// <summary>Writes (or updates) the map's project table, without touching whatever the AI or you wrote outside it.</summary>
    private static void WriteMap(string root, IReadOnlyList<string> folders)
    {
        var name = new DirectoryInfo(root).Name;
        var sb = new StringBuilder();
        sb.AppendLine($"# {name}");
        sb.AppendLine();
        sb.AppendLine("BooSight workspace: several projects that form one system. You work from this folder and can read and edit in all of them.");
        sb.AppendLine();
        sb.AppendLine("| Project | Folder | What it is |");
        sb.AppendLine("|---|---|---|");
        foreach (var f in folders)
            sb.AppendLine($"| {Path.GetFileName(f)} | `{Path.GetRelativePath(root, f).Replace('\\', '/')}` | {Describe(f)} |");
        sb.AppendLine();
        sb.AppendLine("## How to work here");
        sb.AppendLine("- Before changing something, check which project it lives in. If a change spans several (e.g. API + front end), make it in all of them and say so.");
        sb.AppendLine("- Each project is its own git repository: don't commit or push unless asked.");
        sb.AppendLine($"- If a project has its own CLAUDE.md / AGENTS.md, follow its rules too; but for BooSight always use `project` = `{name}`.");
        var map = sb.ToString().TrimEnd();

        foreach (var file in new[] { "CLAUDE.md", "AGENTS.md", "GEMINI.md" })
        {
            var path = Path.Combine(root, file);
            var text = File.Exists(path) ? File.ReadAllText(path) : "";
            int s = text.IndexOf(MapStart, StringComparison.Ordinal), e = text.IndexOf(MapEnd, StringComparison.Ordinal);
            var block = $"{MapStart}\n{map}\n{MapEnd}";
            text = s >= 0 && e > s ? text[..s] + block + text[(e + MapEnd.Length)..] : block + "\n\n" + text.TrimStart();
            File.WriteAllText(path, text.TrimEnd() + "\n");
        }
    }

    /// <summary>One line on what a project is, without AI: its technology (from its files) and the first sentence of its README.</summary>
    public static string Describe(string folder)
    {
        var tech = new List<string>();
        try
        {
            var top = Directory.GetFiles(folder).Select(Path.GetFileName).OfType<string>().ToList();
            var subs = Directory.GetDirectories(folder).Select(Path.GetFileName).OfType<string>().ToList();
            if (top.Any(f => f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))) tech.Add(".NET");
            if (top.Contains("package.json"))
            {
                var pkg = File.ReadAllText(Path.Combine(folder, "package.json"));
                tech.Add(pkg.Contains("\"react\"") ? Loc.T("React") : pkg.Contains("\"@angular/core\"") ? Loc.T("Angular") : pkg.Contains("\"vue\"") ? Loc.T("Vue") : Loc.T("Node"));
            }
            if (top.Any(f => f is "pyproject.toml" or "requirements.txt")) tech.Add(Loc.T("Python"));
            if (top.Contains("go.mod")) tech.Add(Loc.T("Go"));
            if (top.Contains("Cargo.toml")) tech.Add(Loc.T("Rust"));
            if (top.Any(f => f is "pom.xml" or "build.gradle")) tech.Add(Loc.T("Java"));
            if (subs.Any(d => d.EndsWith(".Blazor", StringComparison.OrdinalIgnoreCase))) tech.Add(Loc.T("Blazor"));
            if (top.Any(f => f.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase)) || top.Contains("docker-compose.yml")) tech.Add(Loc.T("Docker"));
            if (subs.Contains("k8s")) tech.Add(Loc.T("Kubernetes"));
            var name = Path.GetFileName(folder);
            var kind = name.Contains("Gateway", StringComparison.OrdinalIgnoreCase) ? "gateway"
                     : System.Text.RegularExpressions.Regex.IsMatch(name, "(?:[a-z]|[_.-])MS$") || name.Contains("Service", StringComparison.OrdinalIgnoreCase) ? "microservicio"
                     : null;
            var readme = ReadmeLine(folder);
            var head = string.Join(", ", new[] { kind, tech.Count > 0 ? string.Join(" · ", tech) : null }.OfType<string>());
            return string.Join(" — ", new[] { head.Length > 0 ? head : null, readme }.OfType<string>()) is { Length: > 0 } d ? d.Replace("|", "/") : "—";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "—"; }
    }

    /// <summary>The README's first sentence with content (no headings, badges or code).</summary>
    private static string? ReadmeLine(string folder)
    {
        var readme = Directory.GetFiles(folder, "README*").FirstOrDefault();
        if (readme is null) return null;
        // GitLab's / GitHub's template README (untouched) says nothing about the project.
        var head = File.ReadLines(readme).Take(80).ToList();
        if (head.Any(l => l.Contains("make it your own", StringComparison.OrdinalIgnoreCase) || l.Contains("Suggestions for a good README", StringComparison.OrdinalIgnoreCase)))
            return null;
        bool inCode = false;
        foreach (var raw in File.ReadLines(readme).Take(60))
        {
            var line = raw.Trim();
            if (line.StartsWith("```")) { inCode = !inCode; continue; }
            // GitLab's / GitHub's template sentences say nothing about the project.
            if (line.Contains("GitLab", StringComparison.OrdinalIgnoreCase) || line.Contains("getting started", StringComparison.OrdinalIgnoreCase)
                || line.Contains("get started", StringComparison.OrdinalIgnoreCase)) continue;
            if (inCode || line.Length < 12 || line[0] is '#' or '!' or '[' or '<' or '|' or '-' or '*' or '>' or '=') continue;
            var dot = line.IndexOf(". ", StringComparison.Ordinal);
            var s = dot > 20 ? line[..(dot + 1)] : line;
            return s.Length > 140 ? s[..137] + Loc.T("…") : s;
        }
        return null;
    }

    // ───── On creation: name and suggestions ─────

    /// <summary>«Shop» + «Shop_OrdersService» → «Shop» (the common start, cut at «_», «-» or «.»).</summary>
    public static string CommonPrefix(IReadOnlyList<string> folders)
    {
        var names = folders.Select(Path.GetFileName).OfType<string>().ToList();
        if (names.Count == 0) return "";
        var prefix = names[0];
        foreach (var n in names.Skip(1))
        {
            int i = 0;
            while (i < prefix.Length && i < n.Length && char.ToLowerInvariant(prefix[i]) == char.ToLowerInvariant(n[i])) i++;
            prefix = prefix[..i];
        }
        return prefix.TrimEnd('_', '-', '.', ' ');
    }

    public static string DefaultName(IReadOnlyList<string> folders)
    {
        var p = CommonPrefix(folders);
        if (p.Length < 2) p = folders.Count > 0 ? Path.GetFileName(folders[0]) ?? Loc.T("System") : Loc.T("System");
        return $"{p}-Workspace";
    }

    /// <summary>
    /// Neighbouring folders that look like the same system (same start: Shop_AuthService, Shop_GraphQLService…), to offer them.
    /// Ones already in, other workspaces and backups don't show.
    /// </summary>
    public static List<string> Suggestions(IReadOnlyList<string> folders)
    {
        if (folders.Count == 0 || Path.GetDirectoryName(folders[0]) is not { } parent) return [];
        var prefix = CommonPrefix(folders);
        if (prefix.Length < 2) prefix = Path.GetFileName(folders[0]) ?? "";
        if (prefix.Length < 2) return [];
        try
        {
            return Directory.GetDirectories(parent)
                .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Where(d => !folders.Any(f => string.Equals(Path.GetFullPath(f).TrimEnd('\\'), d.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                .Where(d => !IsSpace(d) && !Path.GetFileName(d).Contains("backup", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>What the AI is told in the Tools reports when the project is a workspace.</summary>
    public static string ReportNote(string root, IReadOnlyList<string> folders) => folders.Count == 0 ? "" :
        Loc.T("This project is a space with several projects that make up a system: ") +
        string.Join(", ", folders.Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))) +
        ". Analyse them all (the current folder only has the map in CLAUDE.md) and say which project each thing is in.\n\n";
}
