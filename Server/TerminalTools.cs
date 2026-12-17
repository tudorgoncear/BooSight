using System.ComponentModel;
using Boo.Workspace;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Boo.Server;

/// <summary>
/// The terminals the developer shares with the AI in BooSight (an SSH session they signed in to, a server where sudo
/// asks for their password…): the same idea as <see cref="BrowserTools"/>. Nothing is shared unless the developer
/// shares it; in «read and write» they accept each command. The rules live in <see cref="SharedTerminals"/>.
/// </summary>
[McpServerToolType]
public sealed class TerminalTools
{
    /// <summary>The names, to give them standing permission (BooSight itself asks before anything is typed).</summary>
    public static readonly string[] Names = ["terminal_list", "terminal_read", "terminal_send", "terminal_wait"];

    public const string ListDesc =
        "Lists the terminals open in BooSight: id, title, project, whether the developer has shared it with you and how " +
        "(read only, or read and write), and the user@host of its prompt. Use it when you need a server or a session only " +
        "the developer has access to (e.g. an SSH session they signed in to): if the terminal isn't shared, ask them to share it.";
    public const string ReadDesc =
        "The latest lines of a terminal the developer has shared with you, as plain text. You only see what came out after " +
        "they shared it, never passwords.";
    public const string SendDesc =
        "Types in a terminal the developer has shared with you in «read and write» mode (by default followed by Enter) and " +
        "returns what comes out. The developer sees the exact text and accepts or rejects it before it's sent, so send one " +
        "clear command at a time. Never type passwords: if the terminal asks for one, the developer types it. Returns what " +
        "came out in the first seconds; for long commands, follow with terminal_wait.";
    public const string WaitDesc =
        "Waits for a shared terminal: until a text or regular expression comes out, or (without one) until the command " +
        "ends and the prompt is back, and returns what came out since your last call.";

    private static async Task<CallToolResult> Mcp(string tool, string? id = null, string? text = null, bool enter = true,
        int lines = 60, string? until = null, int timeout = 30)
    {
        var r = await SharedTerminals.RunAsync(tool, id, text, enter, lines, until, timeout);
        return new CallToolResult { Content = [new TextContentBlock { Text = r.Text }], IsError = r.IsError };
    }

    [McpServerTool(Name = "terminal_list", ReadOnly = true), Description(ListDesc)]
    public static Task<CallToolResult> List() => Mcp("terminal_list");

    [McpServerTool(Name = "terminal_read", ReadOnly = true), Description(ReadDesc)]
    public static Task<CallToolResult> Read(
        [Description("The terminal's id, from terminal_list (e.g. «t2»).")] string id,
        [Description("How many of the last lines (60 by default, up to 400).")] int lines = 60) =>
        Mcp("terminal_read", id, lines: lines);

    [McpServerTool(Name = "terminal_send", Destructive = true), Description(SendDesc)]
    public static Task<CallToolResult> Send(
        [Description("The terminal's id, from terminal_list.")] string id,
        [Description("What to type: usually one command.")] string text,
        [Description("true = press Enter after it (default).")] bool enter = true) =>
        Mcp("terminal_send", id, text, enter);

    [McpServerTool(Name = "terminal_wait", ReadOnly = true), Description(WaitDesc)]
    public static Task<CallToolResult> Wait(
        [Description("The terminal's id, from terminal_list.")] string id,
        [Description("Regular expression to wait for (e.g. «Done|Error»). Empty = until the prompt is back.")] string? until_regex = null,
        [Description("Maximum seconds to wait (30 by default, up to 300).")] int timeout_s = 30) =>
        Mcp("terminal_wait", id, until: until_regex, timeout: timeout_s);
}
