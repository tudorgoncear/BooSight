using System.Text.Json;

namespace Boo.Ai;

public enum PermissionDecision { Allow, AllowAlways, Deny }

/// <summary>A request from Claude Code to use a tool that needs permission (a command, a website…).</summary>
public sealed class PermissionRequest(string toolName, JsonElement input)
{
    public string ToolName { get; } = toolName;
    public JsonElement Input { get; } = input;
    public TaskCompletionSource<PermissionDecision> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// For «AskUserQuestion» (Claude asks you questions with options): what you answered, keyed by question text.
    /// It goes back to Claude Code inside updatedInput.answers; several chosen options are comma-separated.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Answers { get; set; }

    /// <summary>Are these questions for the user rather than a permission?</summary>
    public bool IsQuestion => ToolName == "AskUserQuestion";

    /// <summary>What it wants to do, in one line: the command, the URL, the file…</summary>
    public string Subject => Str("command") ?? Str("url") ?? Str("query") ?? Str("file_path") ?? Str("path") ?? Readable(Input);

    // The parameters as they are, but readable: indented and with accents as accents (not «á»).
    private static readonly JsonSerializerOptions ReadableJson = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string Readable(JsonElement e) => JsonSerializer.Serialize(e, ReadableJson);

    /// <summary>Claude's explanation of the command, if it gives one.</summary>
    public string? Description => Str("description");

    public string Title => ToolName switch
    {
        "Bash" or "PowerShell" => Loc.T("Claude wants to run a command"),
        "WebFetch" => Loc.T("Claude wants to open a web page"),
        "WebSearch" => Loc.T("Claude wants to search the internet"),
        "Write" or "Edit" or "MultiEdit" or "NotebookEdit" => Loc.T("Claude wants to change a file"),
        _ when ToolName.StartsWith("mcp__", StringComparison.Ordinal) => Loc.F("Claude wants to use the tool {0}", ToolName[5..].Replace("__", " · ")),
        _ => Loc.F("Claude wants to use {0}", ToolName),
    };

    private string? Str(string name) =>
        Input.ValueKind == JsonValueKind.Object && Input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>Who shows the question to the user: the chat of the project Claude is working in.</summary>
public interface IPermissionHost
{
    /// <summary>Has «always» already been said for this tool in the current conversation?</summary>
    bool IsAlwaysAllowed(string toolName);

    /// <summary>Shows the question (called from any thread).</summary>
    void Present(PermissionRequest request);
}

/// <summary>
/// Bridge between Claude Code and BooSight's chat for permissions. Claude Code, in non-interactive mode, asks
/// BooSight's «approve_permission» MCP tool (--permission-prompt-tool option); BooSight shows it in the chat of the project
/// that has a turn running and waits for the user to answer. With no answer within 10 minutes, it is denied.
/// </summary>
public static class PermissionBroker
{
    private static readonly object Gate = new();
    private static readonly List<IPermissionHost> Hosts = [];

    public static void Register(IPermissionHost host) { lock (Gate) { Hosts.Remove(host); Hosts.Add(host); } }
    public static void Unregister(IPermissionHost host) { lock (Gate) Hosts.Remove(host); }

    public static async Task<(PermissionDecision Decision, IReadOnlyDictionary<string, string>? Answers)> AskAsync(string toolName, JsonElement input, CancellationToken ct)
    {
        IPermissionHost? host;
        lock (Gate) host = Hosts.LastOrDefault(); // the most recent turn
        // BooSight's own tools (explain decisions, see pending questions) touch nothing: no asking.
        if (toolName.StartsWith($"mcp__{Services.AgentInstructions.ServerName}__", StringComparison.Ordinal))
            return (PermissionDecision.Allow, null);
        if (host is null) return (PermissionDecision.Deny, null); // nobody is watching: nothing runs
        // Questions are always answered (an «always allow» answers nothing).
        if (toolName != "AskUserQuestion" && host.IsAlwaysAllowed(toolName)) return (PermissionDecision.Allow, null);

        var request = new PermissionRequest(toolName, input.Clone());
        host.Present(request);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        await using (timeout.Token.Register(() => request.Decision.TrySetResult(PermissionDecision.Deny)))
        {
            var decision = await request.Decision.Task;
            return (decision, request.Answers);
        }
    }
}
