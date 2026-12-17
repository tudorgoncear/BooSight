using System.ComponentModel;
using System.Text.Json;
using Boo.Ai;
using ModelContextProtocol.Server;

namespace Boo.Server;

/// <summary>
/// Tool Claude Code uses (with --permission-prompt-tool) to ask whether it may use a tool
/// that needs permission, usually a command. BooSight shows the question in the chat and returns whatever the user says,
/// in the format Claude Code expects: {"behavior":"allow","updatedInput":…} or {"behavior":"deny","message":…}.
/// </summary>
[McpServerToolType]
public sealed class PermissionTools
{
    [McpServerTool(Name = "approve_permission")]
    [Description("Internal BooSight use: Claude Code asks here whether it may use a tool that needs permission. Don't call it directly.")]
    public static async Task<string> ApprovePermission(
        [Description("Tool it wants to use (Bash, WebFetch…).")] string tool_name,
        [Description("Parameters it wants to use it with.")] JsonElement input,
        [Description("Call id.")] string? tool_use_id = null,
        CancellationToken cancellationToken = default)
    {
        var (decision, answers) = await PermissionBroker.AskAsync(tool_name, input, cancellationToken);
        if (decision == PermissionDecision.Deny)
            return JsonSerializer.Serialize(new
            {
                behavior = "deny",
                message = tool_name == "AskUserQuestion"
                    ? "The user didn't answer from BooSight. Ask them in writing in the chat."
                    : "The user didn't allow it from BooSight. Ask them or find another way.",
            });

        // Answered questions: Claude Code receives them in updatedInput.answers (question → chosen option).
        if (answers is not null && input.ValueKind == JsonValueKind.Object)
        {
            var updated = System.Text.Json.Nodes.JsonNode.Parse(input.GetRawText())!.AsObject();
            var map = new System.Text.Json.Nodes.JsonObject();
            foreach (var (q, a) in answers) map[q] = a;
            updated["answers"] = map;
            return new System.Text.Json.Nodes.JsonObject { ["behavior"] = "allow", ["updatedInput"] = updated }.ToJsonString();
        }
        return JsonSerializer.Serialize(new { behavior = "allow", updatedInput = input });
    }
}
