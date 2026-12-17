using System.IO;
using System.Text.Json;

namespace Boo.Ai;

/// <summary>A «/» command you can type in the chat.</summary>
public sealed record SlashCommand(string Name, string Description, string Kind)
{
    public string Display => "/" + Name;
}

/// <summary>
/// Chat «/» commands: BooSight's (BooSight handles them) and Claude Code's. Claude Code's list is the one it
/// announces itself when starting in non-interactive mode (it includes your skills), so only the ones that work there show up.
/// Saved in %LocalAppData%\BooSight\slash-commands.json to have it before the first message.
/// </summary>
public static class SlashCommands
{
    public static readonly IReadOnlyList<SlashCommand> BooSight =
    [
        new("nuevo", Loc.T("Start a new chat (the current one stays in the history)"), "BooSight"),
        new("clear", Loc.T("Same as /new"), "BooSight"),
        new("historial", Loc.T("Opens earlier conversations"), "BooSight"),
    ];

    /// <summary>Description of the most used Claude Code commands.</summary>
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["compact"] = Loc.T("Summarizes the conversation to free up context"),
        ["context"] = Loc.T("How much context the conversation uses"),
        ["cost"] = Loc.T("Your subscription usage"),
        ["usage"] = Loc.T("Your subscription usage and limits"),
        ["init"] = Loc.T("Create a CLAUDE.md describing the project"),
        ["code-review"] = Loc.T("Reviews the changes for bugs"),
        ["security-review"] = Loc.T("Security review of the changes"),
        ["simplify"] = Loc.T("Suggests simplifications of the changed code"),
        ["verify"] = Loc.T("Checks that a change really works"),
        ["debug"] = Loc.T("Helps find the cause of a bug"),
        ["run"] = Loc.T("Starts the project's app to try a change"),
        ["model"] = Loc.T("Model Claude is using"),
        ["effort"] = Loc.T("Reasoning effort level"),
        ["insights"] = Loc.T("Summary of how you use Claude Code"),
        ["recap"] = Loc.T("Summary of what was done in the conversation"),
        ["goal"] = Loc.T("Sets a goal for the session"),
        ["doctor"] = Loc.T("Diagnostics of the Claude Code installation"),
        ["batch"] = Loc.T("Runs several changes in parallel"),
    };

    /// <summary>Commands that make no sense in BooSight (interactive screens, terminal settings, paid cloud…).</summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "config", "color", "focus", "heapdump", "agents", "mcp", "rename", "import", "reload-plugins", "reload-skills",
        "auto-mode-setup", "team-onboarding", "design-consent", "design-revoke", "list-agents", "workflow-launch-exec",
        "extra-usage", "usage-credits", "output-style", "ultrareview", "loop", "schedule", "autocompact", "fast",
        "clear", "fewer-permission-prompts", "update-config", "skill-doctor", "keybindings-help",
    };

    private static readonly string CacheFile = global::Boo.Services.AppPaths.In("slash-commands.json");

    private sealed record Cache(List<string> Commands, List<string> Skills);

    private static Cache _claude = Load();

    public static event Action? Changed;

    /// <summary>Called by ClaudeCodeProvider with what Claude Code announces at startup.</summary>
    public static void UpdateClaude(IEnumerable<string> commands, IEnumerable<string> skills)
    {
        var next = new Cache(commands.Distinct().ToList(), skills.Distinct().ToList());
        if (next.Commands.SequenceEqual(_claude.Commands)) return;
        _claude = next;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(next));
        }
        catch (IOException) { /* sin caché: se vuelve a pedir la próxima vez */ }
        Changed?.Invoke();
    }

    /// <summary>Commands for the chosen AI: BooSight's always; Claude Code's only if you're talking to Claude Code.</summary>
    public static IReadOnlyList<SlashCommand> For(bool claudeCode)
    {
        var list = new List<SlashCommand>(BooSight);
        if (!claudeCode) return list;

        var skills = new HashSet<string>(_claude.Skills, StringComparer.OrdinalIgnoreCase);
        foreach (var name in _claude.Commands.Where(n => !n.StartsWith("__", StringComparison.Ordinal) && !Hidden.Contains(n)))
        {
            bool isSkill = skills.Contains(name) || name.Contains(':');
            list.Add(new SlashCommand(name,
                Known.TryGetValue(name, out var d) ? d : isSkill ? Loc.T("Claude Code skill") : Loc.T("Claude Code command"),
                isSkill ? "skill" : Loc.T("Claude Code")));
        }
        // BooSight first, then known Claude Code commands, then the rest and skills last.
        return list
            .OrderBy(c => c.Kind == "BooSight" ? 0 : Known.ContainsKey(c.Name) ? 1 : c.Kind == "skill" ? 3 : 2)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Cache Load()
    {
        try
        {
            if (File.Exists(CacheFile) && JsonSerializer.Deserialize<Cache>(File.ReadAllText(CacheFile)) is { } c) return c;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        // Before the first message: the usual ones that work in non-interactive mode.
        return new Cache(["compact", "context", "usage", "init", "code-review", "security-review", "simplify", "model"], []);
    }
}
