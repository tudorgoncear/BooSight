using System.Text.Json;

namespace Boo.Ai;

/// <summary>
/// Codex CLI in non-interactive mode (`codex exec --json`). Only shows up if `codex` is installed.
/// Experimental: Codex's event format changes between versions, so it is parsed leniently.
/// </summary>
public sealed class CodexProvider(string exePath, int booPort = 5199) : IAiProvider
{
    private string? _threadId;

    public string Name => Loc.T("Codex");

    public void ResetConversation() => _threadId = null;

    public string? SaveState() => _threadId;
    public void LoadState(string? state) => _threadId = string.IsNullOrWhiteSpace(state) ? null : state;

    public static string? Locate() => ProcessRunner.FindOnPath("codex");

    public async Task RunTurnAsync(TurnRequest req, IProgress<AgentEvent> events, CancellationToken ct)
    {
        var args = new List<string> { "exec", "--json", "--skip-git-repo-check" };
        if (!string.IsNullOrWhiteSpace(req.Model)) args.AddRange(["--model", req.Model]);
        args.AddRange(req.Mode switch
        {
            PermissionMode.ReadOnly => ["--sandbox", "read-only"],
            PermissionMode.Full => ["--dangerously-bypass-approvals-and-sandbox"],
            _ => ["--sandbox", "workspace-write"],
        });
        // Reasoning effort (Codex: low, medium, high; anything above stays at high).
        if (!string.IsNullOrEmpty(req.Effort))
        {
            args.Add("-c");
            args.Add($"model_reasoning_effort={(req.Effort is "xhigh" or "max" ? "high" : req.Effort)}");
        }
        // Images: Codex receives them with its -i option (one per image).
        // BooSight's server (MCP over HTTP): its built-in browser tools (browser_screenshot…) and the explanations.
        args.Add("-c");
        args.Add($"mcp_servers.{Services.AgentInstructions.ServerName}.url=\"{Services.AgentInstructions.McpUrl(booPort)}\"");
        foreach (var dir in req.ExtraDirList) { args.Add("--add-dir"); args.Add(dir); } // the project's other folders
        foreach (var image in req.ImageList) { args.Add("-i"); args.Add(image); }
        if (_threadId is not null) { args.Add("resume"); args.Add(_threadId); }
        args.Add("-"); // the message arrives via stdin

        bool gotAnything = false;
        var started = DateTime.Now;
        long tokens = 0, tokensOut = 0, context = 0;
        var startedCommands = new HashSet<string>(); // commands started whose output hasn't arrived yet

        var (exit, stderr) = await ProcessRunner.RunAsync(exePath, args, req.WorkingDirectory, req.Prompt, line =>
        {
            JsonElement root;
            try { root = JsonDocument.Parse(line).RootElement; }
            catch (JsonException) { return; }

            var type = ClaudeCodeProvider.Str(root, "type") ?? "";
            if (type == "thread.started") _threadId = ClaudeCodeProvider.Str(root, "thread_id") ?? _threadId;

            if (type is "error" or "turn.failed")
            {
                var m = ClaudeCodeProvider.Str(root, "message")
                        ?? (root.TryGetProperty("error", out var err) ? ClaudeCodeProvider.Str(err, "message") : null);
                events.Report(new ErrorEvent(m ?? Loc.T("Codex returned an error.")));
            }

            // Commands: to the read-only terminal tab as soon as they start, and their output when they end.
            if (type == "item.started" && root.TryGetProperty("item", out var startedItem)
                && (ClaudeCodeProvider.Str(startedItem, "type") ?? ClaudeCodeProvider.Str(startedItem, "item_type")) == "command_execution")
            {
                var id = ClaudeCodeProvider.Str(startedItem, "id") ?? Guid.NewGuid().ToString("N");
                startedCommands.Add(id);
                events.Report(new CommandStartedEvent(id, ClaudeCodeProvider.Str(startedItem, "command") ?? "", null, false));
                return;
            }

            // Turn tokens: input_tokens includes what it re-read from cache (cached_input_tokens).
            if (type == "turn.completed" && root.TryGetProperty("usage", out var usage))
            {
                long Num(string n) => usage.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                long cached = Num("cached_input_tokens");
                var u = new UsageEvent(null, Math.Max(0, Num("input_tokens") - cached), Num("output_tokens"), cached, 0);
                tokens += u.Input;
                tokensOut += u.Output;
                context = u.Input + u.CacheRead;
                events.Report(u);
                return;
            }

            if (type != "item.completed" || !root.TryGetProperty("item", out var item)) return;
            gotAnything = true;

            if ((ClaudeCodeProvider.Str(item, "type") ?? ClaudeCodeProvider.Str(item, "item_type")) == "command_execution")
            {
                var id = ClaudeCodeProvider.Str(item, "id") ?? Guid.NewGuid().ToString("N");
                if (!startedCommands.Remove(id))
                    events.Report(new CommandStartedEvent(id, ClaudeCodeProvider.Str(item, "command") ?? "", null, false));
                bool failed = item.TryGetProperty("exit_code", out var code) && code.ValueKind == JsonValueKind.Number && code.GetInt32() != 0
                              || ClaudeCodeProvider.Str(item, "status") == "failed";
                events.Report(new CommandOutputEvent(id, ClaudeCodeProvider.Str(item, "aggregated_output") ?? "", failed));
            }

            switch (ClaudeCodeProvider.Str(item, "type") ?? ClaudeCodeProvider.Str(item, "item_type"))
            {
                case "agent_message" or "assistant_message":
                    if (ClaudeCodeProvider.Str(item, "text") is { Length: > 0 } t) events.Report(new TextEvent(t.Trim()));
                    break;
                case "command_execution":
                    events.Report(new ActivityEvent(Loc.T("Ran: ") + ClaudeCodeProvider.FirstLine(ClaudeCodeProvider.Str(item, "command"))));
                    break;
                case "file_change":
                    if (item.TryGetProperty("changes", out var ch) && ch.ValueKind == JsonValueKind.Array)
                        foreach (var c in ch.EnumerateArray())
                            events.Report(new ActivityEvent(Loc.F("Edited {0}", ProcessRunner.Rel(ClaudeCodeProvider.Str(c, "path"), req.WorkingDirectory))));
                    break;
                case "mcp_tool_call":
                    events.Report(new ActivityEvent(Loc.F("MCP tool: {0}", ClaudeCodeProvider.Str(item, "tool"))));
                    break;
            }
        }, ct);

        if (!gotAnything && exit != 0)
            events.Report(new ErrorEvent(Loc.F("Codex finished with code {0}. {1}", exit, stderr)));
        events.Report(new DoneEvent($"Codex · {(DateTime.Now - started).TotalSeconds:0} s" +
            (context + tokensOut > 0 ? " · " + ClaudeCodeProvider.TokenSummary(context, tokens, tokensOut) : "")));
    }
}
