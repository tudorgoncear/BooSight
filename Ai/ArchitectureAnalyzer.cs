using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Boo.Ai;

/// <summary>A component in the diagram: name, what it does and where it lives.</summary>
public sealed record ArchitectureComponent(string Name, string Description);

/// <summary>A project's architecture diagram: summary, diagram (Mermaid) and components, and when it was made.</summary>
public sealed record ArchitectureResult(string Summary, string Mermaid, IReadOnlyList<ArchitectureComponent> Components, DateTime CreatedAt);

/// <summary>
/// Analyses a project with Claude Code and returns its architecture diagram. Claude works read-only
/// (it can't change anything) and without MCP tools; it answers with a summary, a Mermaid diagram and the components.
/// The last result for each project is saved so it can be viewed again without spending again.
/// </summary>
public static partial class ArchitectureAnalyzer
{
    private const string Prompt = """
        Analyse this project's architecture. It's only to understand it: don't change any file.
        Look at the folder structure, the project files (sln, csproj, package.json, Cargo.toml, pom.xml, pyproject…),
        the configuration (appsettings, docker, k8s, CI) and the entry code, just enough to understand the pieces and how they communicate.

        Answer ONLY with these three parts, {LANGUAGE} and in this order (the words SUMMARY: and COMPONENTS: go as is, untranslated):

        SUMMARY: two or three sentences on what the project is and how it's built.

        ```mermaid
        flowchart TD
          (the architecture diagram)
        ```

        COMPONENTS:
        - Name: what it does (main folder or file)

        Diagram rules:
        - flowchart TD; group with subgraph by layer (for example Frontend, Backend, Data, Infrastructure, External).
        - Nodes: the main applications, projects or modules, the databases (shape [(Database)]),
          external services and whatever deploys or runs things. Between 6 and 25 nodes.
        - Arrows with a short label of how they communicate: A -->|HTTP| B, A -->|EF Core| DB.
        - IDs without spaces or accents; texts in quotes: api["Orders API"].
        - Don't use styles, colours or classes (BooSight adds its own).
        """;

    private static string CacheDir => global::Boo.Services.AppPaths.In("architecture");

    private static string CacheFile(string root)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\').ToLowerInvariant())));
        return Path.Combine(CacheDir, $"{new DirectoryInfo(root).Name}-{hash[..12]}.json");
    }

    /// <summary>The last saved diagram for this project, or null.</summary>
    public static ArchitectureResult? Load(string root)
    {
        try
        {
            var file = CacheFile(root);
            return File.Exists(file) ? JsonSerializer.Deserialize<ArchitectureResult>(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    /// <summary>Asks Claude Code for the analysis (takes a minute or two and uses the subscription).</summary>
    public static async Task<ArchitectureResult> AnalyzeAsync(string root, string? model, string? effort, Action<string> progress, CancellationToken ct,
        IReadOnlyList<string>? extras = null)
    {
        extras ??= [];
        var exe = ClaudeCodeProvider.Locate() ?? throw new InvalidOperationException(Loc.T("Analyzing the project needs Claude Code (install it from “Agents…”)."));
        var args = new List<string> { "-p", "--permission-mode", "plan", "--strict-mcp-config", "--output-format", "stream-json", "--verbose" };
        if (!string.IsNullOrEmpty(model)) { args.Add("--model"); args.Add(model); }
        if (!string.IsNullOrEmpty(effort)) { args.Add("--effort"); args.Add(effort); }
        foreach (var dir in extras) { args.Add("--add-dir"); args.Add(dir); }

        string? result = null, failure = null;
        await ProcessRunner.RunAsync(exe, args, root, Workspace.ProjectSpace.ReportNote(root, extras) + Prompt.Replace("{LANGUAGE}", Loc.IsEnglish ? "in English" : "in Spanish"), line =>
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                switch (ClaudeCodeProvider.Str(r, "type"))
                {
                    case "assistant" when r.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c):
                        foreach (var b in c.EnumerateArray())
                            if (ClaudeCodeProvider.Str(b, "type") == "tool_use")
                                progress(ToolText(ClaudeCodeProvider.Str(b, "name"), b.TryGetProperty("input", out var i) ? i : default, root));
                        break;
                    case "result":
                        result = ClaudeCodeProvider.Str(r, "result");
                        // A usage limit or an expired session also arrive as «result»: they aren't a diagram.
                        if (r.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True)
                            failure = string.IsNullOrWhiteSpace(result) ? Loc.T("Claude Code finished with an error.") : result;
                        break;
                }
            }
            catch (JsonException) { }
        }, ct);

        if (failure is not null) throw new InvalidOperationException(failure);
        if (string.IsNullOrWhiteSpace(result)) throw new InvalidOperationException(Loc.T("Claude Code returned nothing. Are you signed in?"));
        var parsed = Parse(result);
        Directory.CreateDirectory(CacheDir);
        await File.WriteAllTextAsync(CacheFile(root), JsonSerializer.Serialize(parsed), ct);
        return parsed;
    }

    /// <summary>What Claude is doing, in one line («Reading src/Program.cs…»).</summary>
    internal static string ToolText(string? tool, JsonElement input, string root)
    {
        string P(string name) => ProcessRunner.Rel(ClaudeCodeProvider.Str(input, name), root);
        return tool switch
        {
            "Read" => Loc.F("Reading {0}…", P("file_path")),
            "Glob" => Loc.F("Looking for files {0}…", ClaudeCodeProvider.Str(input, "pattern")),
            "Grep" => Loc.F("Searching for “{0}”…", ClaudeCodeProvider.Str(input, "pattern")),
            "Bash" or "PowerShell" => Loc.T("Looking at the project…"),
            _ => Loc.T("Analyzing…"),
        };
    }

    [GeneratedRegex(@"```mermaid\s*\n(.*?)```", RegexOptions.Singleline)]
    private static partial Regex MermaidBlock();

    public static ArchitectureResult Parse(string text)
    {
        var mermaid = MermaidBlock().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : "";
        if (mermaid.Length == 0) throw new InvalidOperationException(Loc.T("The answer had no diagram. Try regenerating it."));

        var summary = Regex.Match(text, @"(?:SUMMARY|RESUMEN):\s*(.+?)(?=\n\s*\n|```|COMPONENTS:|COMPONENTES:|$)", RegexOptions.Singleline) is { Success: true } s
            ? s.Groups[1].Value.Trim() : "";

        var components = new List<ArchitectureComponent>();
        var compIndex = text.IndexOf("COMPONENTS:", StringComparison.OrdinalIgnoreCase);
        if (compIndex < 0) compIndex = text.IndexOf("COMPONENTES:", StringComparison.OrdinalIgnoreCase); // older answers
        if (compIndex >= 0)
            foreach (var line in text[compIndex..].Split('\n').Skip(1))
            {
                var t = line.Trim();
                if (!t.StartsWith("- ") && !t.StartsWith("* ")) { if (components.Count > 0 && t.Length == 0) continue; else if (components.Count > 0) break; else continue; }
                t = t[2..].Replace("**", "").Trim();
                var colon = t.IndexOf(':');
                components.Add(colon > 0 ? new(t[..colon].Trim(), t[(colon + 1)..].Trim()) : new(t, ""));
            }

        return new ArchitectureResult(summary, mermaid, components, DateTime.Now);
    }
}
