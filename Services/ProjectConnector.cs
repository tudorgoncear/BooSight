using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Boo.Services;

/// <summary>
/// "Connects" a project folder: writes the instructions into CLAUDE.md and AGENTS.md
/// (between markers, so it can be run again without duplicating) and registers the MCP server
/// in .mcp.json for Claude Code.
/// </summary>
public static class ProjectConnector
{
    // Must match AgentInstructions.ProjectBlock.
    private const string Start = AgentInstructions.BlockStart;
    private const string End = AgentInstructions.BlockEnd;

    // From when the app was called Boo: the block and the «boo» server are replaced with the new ones when the project is touched.
    private const string OldStart = AgentInstructions.OldBlockStart;
    private const string OldEnd = AgentInstructions.OldBlockEnd;

    public static IReadOnlyList<string> Connect(string folder, AppSettings settings)
    {
        // Check all three configurations before changing any project instructions.
        foreach (var file in new[] { ".mcp.json", ".claude/settings.local.json", ".gemini/settings.json" })
            LoadConfiguration(Path.Combine(folder, file));
        var project = new DirectoryInfo(folder).Name;
        var url = AgentInstructions.McpUrl(settings.Port);

        return
        [
            UpsertBlock(Path.Combine(folder, "CLAUDE.md"), BlockFor("CLAUDE.md", project, settings)),
            UpsertBlock(Path.Combine(folder, "AGENTS.md"), BlockFor("AGENTS.md", project, settings)),
            UpsertMcpJson(Path.Combine(folder, ".mcp.json"), url),
            UpsertClaudeLocalSettings(Path.Combine(folder, ".claude", "settings.local.json")),
            UpsertHandoffHook(Path.Combine(folder, ".claude", "settings.local.json"), project, settings.Port),
            // Gemini CLI (and Qwen Code, a derivative) read GEMINI.md and their own MCP config.
            UpsertBlock(Path.Combine(folder, "GEMINI.md"), BlockFor("GEMINI.md", project, settings)),
            UpsertGeminiSettings(Path.Combine(folder, ".gemini", "settings.json"), url),
        ];
    }

    /// <summary>
    /// BooSight's block for that file: Claude Code (CLAUDE.md) already receives the rules with the MCP server;
    /// the other AIs (AGENTS.md, GEMINI.md) request them with get_rules.
    /// </summary>
    private static string BlockFor(string file, string project, AppSettings settings) =>
        AgentInstructions.ForProject(project, settings, readsServerInstructions: file == "CLAUDE.md");

    /// <summary>Folders of the projects BooSight knows (open in the editor or the last connected) that still exist.</summary>
    public static IEnumerable<string> KnownRoots(AppSettings settings) =>
        Workspace.WorkspaceSessionStore.KnownRoots()
            .Append(settings.LastProjectFolder)
            .OfType<string>()
            .Where(Directory.Exists)
            .Select(p => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar))
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Updates BooSight's block in all known projects that already have it. Returns how many changed.</summary>
    public static int RefreshKnownProjects(AppSettings settings)
    {
        int projects = 0;
        foreach (var root in KnownRoots(settings))
            if (RefreshExisting(root, settings) > 0) projects++;
        return projects;
    }

    /// <summary>
    /// Rewrites BooSight's block in a project's files that ALREADY have it (CLAUDE.md, AGENTS.md, GEMINI.md),
    /// so AIs read the new rules without reconnecting. Creates no files and touches nothing else.
    /// Returns how many files changed.
    /// </summary>
    public static int RefreshExisting(string folder, AppSettings settings)
    {
        var project = new DirectoryInfo(folder).Name;
        int changed = 0;
        bool wasBoo = false;
        foreach (var name in new[] { "CLAUDE.md", "AGENTS.md", "GEMINI.md" })
        {
            var path = Path.Combine(folder, name);
            try
            {
                if (!File.Exists(path)) continue;
                var before = File.ReadAllText(path);
                bool old = before.Contains(OldStart, StringComparison.Ordinal);
                if (!before.Contains(Start, StringComparison.Ordinal) && !old) continue;
                wasBoo |= old;
                UpsertBlock(path, BlockFor(name, project, settings));
                if (File.ReadAllText(path) != before) changed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* archivo bloqueado: se queda como estaba */ }
        }

        // Connected before session handoff existed: the hook is added (only if already connected).
        if (File.Exists(Path.Combine(folder, "CLAUDE.md")) &&
            File.ReadAllText(Path.Combine(folder, "CLAUDE.md")).Contains(Start, StringComparison.Ordinal))
        {
            try
            {
                var hookFile = Path.Combine(folder, ".claude", "settings.local.json");
                var before = File.Exists(hookFile) ? File.ReadAllText(hookFile) : "";
                UpsertHandoffHook(hookFile, project, settings.Port);
                if (File.ReadAllText(hookFile) != before) changed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // Connected when the app was called Boo: the «boo» server is renamed «boosight» where it was already registered
        // (without creating new files).
        if (wasBoo || McpHasOldServer(Path.Combine(folder, ".mcp.json")))
        {
            var url = AgentInstructions.McpUrl(settings.Port);
            try
            {
                if (File.Exists(Path.Combine(folder, ".mcp.json"))) { UpsertMcpJson(Path.Combine(folder, ".mcp.json"), url); changed++; }
                if (File.Exists(Path.Combine(folder, ".claude", "settings.local.json"))) UpsertClaudeLocalSettings(Path.Combine(folder, ".claude", "settings.local.json"));
                if (File.Exists(Path.Combine(folder, ".gemini", "settings.json"))) UpsertGeminiSettings(Path.Combine(folder, ".gemini", "settings.json"), url);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return changed;
    }

    private static string UpsertGeminiSettings(string path, string url)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var root = LoadConfiguration(path);

        if (root["mcpServers"] is not JsonObject servers)
            root["mcpServers"] = servers = new JsonObject();

        servers.Remove(AgentInstructions.OldServerName);
        servers[AgentInstructions.ServerName] = new JsonObject { ["httpUrl"] = url };
        Write(path, root);
        return Loc.T("Registered the MCP server for Gemini CLI in .gemini/settings.json");
    }

    /// <summary>Writes to a temp file and swaps it for the original: if something cuts off halfway, the user's CLAUDE.md isn't left empty.</summary>
    private static void WriteSafely(string path, string text)
    {
        var tmp = path + ".boosight.tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    private static string UpsertBlock(string path, string block)
    {
        var name = Path.GetFileName(path);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, $"{Start}\n{block.Trim()}\n{End}\n");
            return $"Creado {name}";
        }

        var text = File.ReadAllText(path);
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var wrapped = $"{Start}{nl}{block.Trim().ReplaceLineEndings(nl)}{nl}{End}";

        int s = text.IndexOf(Start, StringComparison.Ordinal);
        int e = text.IndexOf(End, StringComparison.Ordinal);
        if (s >= 0 && e > s)
        {
            var updated = text[..s] + wrapped + text[(e + End.Length)..];
            if (updated == text) return Loc.F("{0} was already up to date", name);
            WriteSafely(path, updated);
            return Loc.F("Updated the BooSight block in {0}", name);
        }
        // The block from when the app was called Boo: replaced in place.
        s = text.IndexOf(OldStart, StringComparison.Ordinal);
        e = text.IndexOf(OldEnd, StringComparison.Ordinal);
        if (s >= 0 && e > s)
        {
            WriteSafely(path, text[..s] + wrapped + text[(e + OldEnd.Length)..]);
            return Loc.F("Replaced the Boo block with the BooSight one in {0}", name);
        }

        var sep = text.Length == 0 ? "" : text.EndsWith('\n') ? nl : nl + nl;
        File.AppendAllText(path, sep + wrapped + nl);
        return Loc.F("Added the BooSight block at the end of {0}", name);
    }

    private static string UpsertMcpJson(string path, string url)
    {
        var root = LoadConfiguration(path);

        if (root["mcpServers"] is not JsonObject servers)
            root["mcpServers"] = servers = new JsonObject();

        servers.Remove(AgentInstructions.OldServerName);
        servers[AgentInstructions.ServerName] = new JsonObject { ["type"] = "http", ["url"] = url };
        Write(path, root);
        return Loc.T("Registered the MCP server in .mcp.json");
    }

    /// <summary>Approves the .mcp.json server in Claude Code so it doesn't ask when opening the project.</summary>
    private static string UpsertClaudeLocalSettings(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var root = LoadConfiguration(path);

        if (root["enabledMcpjsonServers"] is not JsonArray arr)
            root["enabledMcpjsonServers"] = arr = new JsonArray();

        foreach (var old in arr.Where(n => n?.GetValue<string>() == AgentInstructions.OldServerName).ToList()) arr.Remove(old);
        if (!arr.Any(n => n?.GetValue<string>() == AgentInstructions.ServerName))
            arr.Add(AgentInstructions.ServerName);

        Write(path, root);
        return Loc.T("Approved the server in .claude/settings.local.json");
    }

    /// <summary>
    /// Claude Code's SessionStart hook: after /clear or when compacting, it asks BooSight for the latest session handoff
    /// (save_handoff) and what it returns enters the new session. If BooSight is closed, nothing happens.
    /// The file's other hooks are respected; BooSight's is recognised by «/api/handoff».
    /// </summary>
    private static string UpsertHandoffHook(string path, string project, int port)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var root = LoadConfiguration(path);

        if (root["hooks"] is not JsonObject hooks) root["hooks"] = hooks = new JsonObject();
        if (hooks["SessionStart"] is not JsonArray start) hooks["SessionStart"] = start = new JsonArray();

        // curl.exe (not «curl», which in PowerShell 5 is a different command); -f: if another program answers with an error, nothing is injected.
        var command = $"curl.exe -sf --max-time 3 \"http://localhost:{port}/api/handoff?project={Uri.EscapeDataString(project)}\"";
        foreach (var old in start.Where(n => n?.ToJsonString().Contains("/api/handoff", StringComparison.Ordinal) == true).ToList())
            start.Remove(old);
        start.Add(new JsonObject
        {
            ["matcher"] = "clear|compact",
            ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = command }),
        });

        Write(path, root);
        return Loc.T("Session handoff after /clear (hook in .claude/settings.local.json)");
    }

    /// <summary>Does .mcp.json still have the pre-rename «boo» server?</summary>
    private static bool McpHasOldServer(string path)
    {
        try { return File.Exists(path) && File.ReadAllText(path).Contains($"\"{AgentInstructions.OldServerName}\"", StringComparison.Ordinal); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool IsConnected(string folder)
    {
        try
        {
            if (!TryLoad(Path.Combine(folder, ".mcp.json"), out var root, out _) ||
                root["mcpServers"] is not JsonObject servers) return false;
            return servers[AgentInstructions.ServerName] is JsonObject || servers[AgentInstructions.OldServerName] is JsonObject;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static JsonObject LoadConfiguration(string path)
    {
        if (!TryLoad(path, out var config, out var error))
            throw new IOException(Loc.F("Check {0} before connecting the project. {1}", path, error));
        bool invalid = Path.GetFileName(path) == "settings.local.json"
            ? config["hooks"] is not (null or JsonObject)
              || config["hooks"]?["SessionStart"] is not (null or JsonArray)
              || config["enabledMcpjsonServers"] is not (null or JsonArray)
              || (config["enabledMcpjsonServers"] is JsonArray servers &&
                  servers.Any(s => s is not JsonValue v || !v.TryGetValue<string>(out _)))
            : config["mcpServers"] is not (null or JsonObject);
        if (invalid || Directory.Exists(path) || File.Exists(Path.GetDirectoryName(path)))
            throw new IOException(Loc.F("Check {0} before connecting the project. {1}", path, Loc.T("Unexpected configuration format.")));
        return config;
    }

    private static bool TryLoad(string path, out JsonObject root, out string? error)
    {
        root = new JsonObject();
        error = null;
        if (!File.Exists(path)) return true;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject o)
            {
                root = o;
                return true;
            }
            error = Loc.T("The JSON must be an object.");
            return false;
        }
        catch (JsonException ex)
        {
            error = Loc.F("Invalid JSON at line {0}.", (ex.LineNumber ?? 0) + 1);
            return false;
        }
    }

    private static void Write(string path, JsonObject root) =>
        // Without escaping quotes or accents (\u0022…): you read this file too.
        WriteSafely(path, root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n");
}
