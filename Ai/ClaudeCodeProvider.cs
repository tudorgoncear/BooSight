using System.IO;
using System.Text.Json;

namespace Boo.Ai;

/// <summary>
/// Claude Code in non-interactive mode (`claude -p --output-format stream-json`).
/// Uses the session already signed in on the PC, so no API key is needed.
/// Claude edits the files itself; if the project has a .mcp.json with BooSight, it also explains its decisions.
/// </summary>
public sealed class ClaudeCodeProvider(string exePath, int booPort = 5199) : IAiProvider
{
    private string? _sessionId;

    public string Name => Loc.T("Claude Code");

    public void ResetConversation() { Close(); _sessionId = null; }

    // Claude Code saves the conversation itself: the id is enough to continue it with --resume.
    public string? SaveState() => _sessionId;
    public void LoadState(string? state) => _sessionId = string.IsNullOrWhiteSpace(state) ? null : state;

    /// <summary>Looks for claude on the PATH or, failing that, the one bundled with the Cursor or Windsurf extension (newest version).</summary>
    public static string? Locate()
    {
        if (ProcessRunner.FindOnPath("claude") is { } onPath) return onPath;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string> { Path.Combine(home, ".local", "bin", "claude.exe") };

        foreach (var root in new[] { ".cursor", ".windsurf" })
        {
            var ext = Path.Combine(home, root, "extensions");
            if (!Directory.Exists(ext)) continue;
            candidates.AddRange(Directory.GetDirectories(ext, "anthropic.claude-code-*")
                .OrderByDescending(d => ParseVersion(Path.GetFileName(d)))
                .Select(d => Path.Combine(d, "resources", "native-binary", "claude.exe")));
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    private static Version ParseVersion(string folder)
    {
        var part = folder.Replace("anthropic.claude-code-", "").Split('-')[0];
        return Version.TryParse(part, out var v) ? v : new Version(0, 0);
    }

    // ── A single claude.exe per conversation ──
    // It stays open between messages (stream-json input): each new message is written to its stdin. That way what it leaves
    // in the background (subagents, commands with run_in_background) stays alive and its result reaches the conversation.
    // With --replay-user-messages Claude Code echoes each message when it reads it: that is how we know it has it.

    private sealed class Session
    {
        public required System.Diagnostics.Process Proc { get; init; }
        public required string Key { get; init; }
        public required System.Threading.Channels.Channel<string> Out { get; init; }
        public required System.Text.StringBuilder StdErr { get; init; }
        public string Wd { get; init; } = "";
        /// <summary>What arrived between messages (subagents working, notices): the next turn reads it.</summary>
        public Queue<string> Pending { get; } = new();
        public object Gate { get; } = new();
        private readonly SemaphoreSlim _write = new(1, 1);

        public bool Alive { get { try { return !Proc.HasExited; } catch { return false; } } }

        public async Task<bool> WriteAsync(string line)
        {
            await _write.WaitAsync();
            try { await Proc.StandardInput.WriteAsync(line); await Proc.StandardInput.FlushAsync(); return true; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { return false; }
            finally { _write.Release(); }
        }

        public void Kill()
        {
            try { if (!Proc.HasExited) Proc.Kill(entireProcessTree: true); } catch { /* ya terminó */ }
            Out.Writer.TryComplete();
        }
    }

    private Session? _session;
    private int _turnActive; // 1 while a turn is reading the output
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _liveSent = new();
    // What stays open from one turn to the next: subagents and background commands whose result hasn't arrived yet.
    private readonly HashSet<string> _subagentIds = [];
    private readonly HashSet<string> _commandIds = [];
    // Subagents started in the background: the immediate result of their call is just «started»; they really finish
    // when their task_notification arrives.
    private readonly HashSet<string> _backgroundIds = [];
    private readonly HashSet<string> _idleCounted = [];

    /// <summary>
    /// What a background subagent does between messages (when no turn is open): for the «Agents» tab.
    /// Arrives on another thread.
    /// </summary>
    public event Action<AgentEvent>? IdleEvent;

    /// <summary>
    /// Claude Code started writing without you sending anything: something it had in the background finished
    /// (a subagent, a command) and it is reporting it. Whoever uses this opens a turn with no message to show it.
    /// </summary>
    public event Action? UnpromptedOutput;

    public bool SupportsLiveMessages => true;

    public bool SendLive(string text)
    {
        var s = _session;
        if (s is null || !s.Alive || Volatile.Read(ref _turnActive) == 0) return false;
        _liveSent.Enqueue(text.Trim());
        _ = s.WriteAsync(UserLine(text));
        return true;
    }

    /// <summary>Closes the conversation: ends claude.exe and everything it started (subagents, servers…).</summary>
    public void Close()
    {
        var s = Interlocked.Exchange(ref _session, null);
        s?.Kill();
        lock (_subagentIds) { _subagentIds.Clear(); _commandIds.Clear(); _backgroundIds.Clear(); }
    }

    /// <summary>A user message in the stream-json input format (one line).</summary>
    private static string UserLine(string text) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = new[] { new { type = "text", text } } },
        }) + "\n";

    /// <summary>
    /// With added folders (the projects of a workspace), Claude Code also reads their CLAUDE.md, so it follows the rules
    /// of each project. Without added folders, nothing.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? AdditionalDirsEnv(TurnRequest req) =>
        req.ExtraDirList.Count == 0 ? null : new Dictionary<string, string> { ["CLAUDE_CODE_ADDITIONAL_DIRECTORIES_CLAUDE_MD"] = "1" };

    public async Task RunTurnAsync(TurnRequest req, IProgress<AgentEvent> events, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose",
            "--input-format", "stream-json", "--replay-user-messages",
            "--permission-mode", req.Mode switch
            {
                PermissionMode.ReadOnly => "plan",
                PermissionMode.Full => "bypassPermissions",
                _ => "acceptEdits",
            },
        };
        // (--resume is added by EnsureSession: adding it here would change the session key and restart Claude Code after the first message)
        // Model and effort chosen in the chat (they can change mid-conversation: they apply to this turn).
        if (!string.IsNullOrEmpty(req.Model)) { args.Add("--model"); args.Add(req.Model); }
        if (!string.IsNullOrEmpty(req.Effort)) { args.Add("--effort"); args.Add(req.Effort); }
        foreach (var dir in req.ExtraDirList) { args.Add("--add-dir"); args.Add(dir); } // the project's other folders

        // BooSight's server, always (even if the project isn't connected, and in any mode): its built-in
        // browser tools (see what the user sees, reload, console…) can be used without asking.
        args.Add("--mcp-config");
        // In a file and not inline: if Claude Code is installed with npm (claude.cmd), cmd.exe would mangle the JSON quotes.
        var mcpConfig = Services.AppPaths.In($"claude-mcp-{booPort}.json");
        // Shared between windows: only written if it changes (two windows at once collided when writing it every turn).
        var mcpJson = new System.Text.Json.Nodes.JsonObject
        {
            ["mcpServers"] = new System.Text.Json.Nodes.JsonObject
            {
                [Services.AgentInstructions.ServerName] = new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "http",
                    ["url"] = Services.AgentInstructions.McpUrl(booPort),
                },
            },
        }.ToJsonString();
        try { if (!File.Exists(mcpConfig) || File.ReadAllText(mcpConfig) != mcpJson) File.WriteAllText(mcpConfig, mcpJson); }
        catch (IOException) { /* otra ventana lo está escribiendo igual */ }
        args.Add(mcpConfig);
        args.Add("--allowedTools");
        // Pre-approved: only the ones that look. browser_eval (JavaScript with your sessions) and browser_navigate
        // go through the normal permission.
        // The terminal ones too: the developer chose to share the terminal, and BooSight itself shows each command
        // before typing it (asking twice would be noise).
        args.Add(string.Join(",", Server.BrowserTools.Names.Except(["browser_eval", "browser_navigate"]).Concat(Server.TerminalTools.Names)
            .Select(t => $"mcp__{Services.AgentInstructions.ServerName}__{t}")));

        // In «Edit», whatever needs permission (commands, websites…) is asked in BooSight's chat instead of being denied:
        // Claude Code calls BooSight's «approve_permission» MCP tool.
        if (req.Mode == PermissionMode.Edit)
        {
            args.Add("--permission-prompt-tool");
            args.Add($"mcp__{Services.AgentInstructions.ServerName}__approve_permission");
        }

        // Images: Claude Code opens them itself with its Read tool. The attachments folder (outside the project) is always
        // passed: that way a message with images doesn't force a process restart.
        args.Add("--add-dir");
        args.Add(Workspace.Attachments.Dir);
        var prompt = req.Prompt;
        if (req.ImageList.Count > 0) prompt += Workspace.Attachments.PromptNote(req.ImageList);
        bool unprompted = prompt.Length == 0; // turn with no message: what it reported when something in the background finished

        bool gotResult = false;   // some final answer arrived
        bool lastWasResult = false; // and it is the last thing that arrived (if it keeps writing afterwards, the turn isn't over)
        bool sawAssistant = false;
        var commandIds = _commandIds; // commands started whose output hasn't arrived yet (also from earlier turns)
        var started = DateTime.Now;
        // Subagents: the main agent starts them with the Task/Agent tool; their messages arrive tagged with
        // parent_tool_use_id = that call's id. Their report comes back as that call's result (even in another turn).
        var subagentIds = _subagentIds;
        var countedMessages = new HashSet<string>(); // each model call may arrive over several lines: count the tokens once
        long tokIn = 0, tokOut = 0, tokCacheRead = 0, tokCacheWrite = 0, context = 0;
        long lastLine = DateTime.Now.Ticks; // for the safety net for live messages
        var lastMainLine = DateTime.Now;     // the last thing the main agent wrote

        void Handle(string line)
        {
            Interlocked.Exchange(ref lastLine, DateTime.Now.Ticks);
            JsonElement root;
            try { root = JsonDocument.Parse(line).RootElement; }
            catch (JsonException) { return; }

            var type = Str(root, "type");
            // Only the main agent counts: what background subagents write (and system notices)
            // doesn't keep the turn «open»; meanwhile it keeps showing in «Agents».
            if (Str(root, "parent_tool_use_id") is null && type != "system")
            {
                lastWasResult = type == "result";
                lastMainLine = DateTime.Now;
                if (type == "assistant") sawAssistant = true;
            }
            switch (type)
            {
                case "system" when Str(root, "subtype") == "init":
                    _sessionId = Str(root, "session_id") ?? _sessionId;
                    // The list of «/» commands that work in this mode (including skills): for the chat menu.
                    if (root.TryGetProperty("slash_commands", out var cmds) && cmds.ValueKind == JsonValueKind.Array)
                        SlashCommands.UpdateClaude(
                            cmds.EnumerateArray().Select(c => c.GetString()).OfType<string>(),
                            root.TryGetProperty("skills", out var sk) && sk.ValueKind == JsonValueKind.Array
                                ? sk.EnumerateArray().Select(s => s.ValueKind == JsonValueKind.String ? s.GetString() : Str(s, "name")).OfType<string>()
                                : []);
                    break;

                case "system" when Str(root, "subtype") == "task_started":
                    if (Str(root, "tool_use_id") is { } bgId && subagentIds.Contains(bgId)
                        && (Flag(root, "is_backgrounded") || Flag(root, "is_background")))
                        MarkBackground(bgId, events.Report);
                    break;

                case "system" when Str(root, "subtype") == "task_notification":
                    if (BackgroundFinished(root) is { } fin) events.Report(fin);
                    break;

                case "system" when Str(root, "subtype") == "compact_boundary":
                {
                    // It summarised the conversation (compact): what came before is now a summary.
                    var meta = root.TryGetProperty("compact_metadata", out var cm) ? cm : root;
                    long Tok(string n) => meta.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                    events.Report(new CompactedEvent(Str(meta, "trigger") != "manual", Tok("pre_tokens"), Tok("post_tokens")));
                    break;
                }

                case "assistant":
                {
                    if (!root.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var content)) break;
                    var parent = Str(root, "parent_tool_use_id"); // null = the main agent
                    if (msg.TryGetProperty("usage", out var usage) && (Str(msg, "id") is not { } mid || countedMessages.Add(mid)))
                    {
                        long Num(string n) => usage.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                        var u = new UsageEvent(parent, Num("input_tokens"), Num("output_tokens"),
                            Num("cache_read_input_tokens"), Num("cache_creation_input_tokens"));
                        tokIn += u.Input; tokOut += u.Output; tokCacheRead += u.CacheRead; tokCacheWrite += u.CacheWrite;
                        if (parent is null) context = u.Input + u.CacheRead + u.CacheWrite;
                        events.Report(u);
                    }
                    foreach (var block in content.EnumerateArray())
                    {
                        // A subagent's output goes to its card in «Agents», not to the chat.
                        if (parent is not null)
                        {
                            switch (Str(block, "type"))
                            {
                                case "text" when Str(block, "text") is { Length: > 0 } st:
                                    events.Report(new SubagentActivityEvent(parent, st.Trim(), IsText: true));
                                    break;
                                case "tool_use":
                                {
                                    var sname = Str(block, "name") ?? Loc.T("tool");
                                    var sinput = block.TryGetProperty("input", out var si) ? si : default;
                                    events.Report(new SubagentActivityEvent(parent, Describe(sname, sinput, req.WorkingDirectory), IsText: false));
                                    if (Str(block, "id") is { } sid && sname is "Bash" or "PowerShell")
                                    {
                                        commandIds.Add(sid);
                                        events.Report(new CommandStartedEvent(sid, Str(sinput, "command") ?? "", Str(sinput, "description"), false));
                                    }
                                    break;
                                }
                            }
                            continue;
                        }
                        switch (Str(block, "type"))
                        {
                            case "text" when Str(block, "text") is { Length: > 0 } t:
                                events.Report(new TextEvent(t.Trim()));
                                break;
                            case "tool_use":
                            {
                                var name = Str(block, "name") ?? Loc.T("tool");
                                var input = block.TryGetProperty("input", out var inp) ? inp : default;
                                events.Report(new ActivityEvent(Describe(name, input, req.WorkingDirectory)));
                                if (name is "Task" or "Agent" && Str(block, "id") is { } aid)
                                {
                                    subagentIds.Add(aid);
                                    events.Report(new SubagentStartedEvent(aid, Str(input, "description") ?? Loc.T("Subagent"),
                                        Str(input, "prompt") ?? "", Str(input, "subagent_type")));
                                }
                                // Commands: also to the read-only terminal tab, with their output when it arrives.
                                if (Str(block, "id") is { } id && name is "Bash" or "PowerShell" or "BashOutput")
                                {
                                    commandIds.Add(id);
                                    var command = name == "BashOutput"
                                        ? Loc.F("(watching the output of background process {0})", Str(input, "bash_id") ?? Str(input, "shell_id"))
                                        : Str(input, "command") ?? "";
                                    bool background = input.ValueKind == JsonValueKind.Object && input.TryGetProperty("run_in_background", out var bg)
                                                      && bg.ValueKind == JsonValueKind.True;
                                    events.Report(new CommandStartedEvent(id, command, Str(input, "description"), background));
                                }
                                break;
                            }
                        }
                    }
                    break;
                }

                case "user" when Str(root, "parent_tool_use_id") is null && ReplayedText(root) is { } replayed:
                    // A message of yours that Claude Code just read (--replay-user-messages): if it is one of those
                    // sent during the work, the chat says so.
                    if (_liveSent.TryPeek(out var first) && Same(first, replayed))
                    {
                        _liveSent.TryDequeue(out _);
                        events.Report(new LiveMessageReadEvent(replayed));
                    }
                    break;

                case "user":
                {
                    // Tool results: only errors in the chat; command output goes to the terminal;
                    // a subagent's report goes to its card in «Agents».
                    var uparent = Str(root, "parent_tool_use_id");
                    if (root.TryGetProperty("message", out var um) && um.TryGetProperty("content", out var uc) && uc.ValueKind == JsonValueKind.Array)
                        foreach (var b in uc.EnumerateArray())
                        {
                            if (Str(b, "type") != "tool_result") continue;
                            bool failed = b.TryGetProperty("is_error", out var isErr) && isErr.ValueKind == JsonValueKind.True;
                            var rid = Str(b, "tool_use_id");
                            if (rid is not null && subagentIds.Contains(rid) && !failed
                                && (IsBackground(rid) || ToolResultText(b).StartsWith("Async agent launched", StringComparison.Ordinal)))
                                MarkBackground(rid, events.Report); // just «started»: still working
                            else if (rid is not null && subagentIds.Remove(rid))
                                events.Report(new SubagentDoneEvent(rid, ToolResultText(b), failed));
                            else if (failed)
                            {
                                var why = Loc.T("↳ failed: ") + FirstLine(ToolResultText(b));
                                if (uparent is null) events.Report(new ActivityEvent("  " + why));
                                else events.Report(new SubagentActivityEvent(uparent, why, IsText: false));
                            }
                            if (rid is not null && commandIds.Remove(rid))
                                events.Report(new CommandOutputEvent(rid, ToolResultText(b), failed));
                        }
                    break;
                }

                case "result":
                    gotResult = true;
                    // The model's real memory (modelUsage.<model>.contextWindow): 200k, 1M… The largest of the ones it used.
                    if (root.TryGetProperty("modelUsage", out var usageByModel) && usageByModel.ValueKind == JsonValueKind.Object)
                    {
                        long window = 0;
                        foreach (var mu in usageByModel.EnumerateObject())
                            if (mu.Value.TryGetProperty("contextWindow", out var cw) && cw.ValueKind == JsonValueKind.Number)
                                window = Math.Max(window, cw.GetInt64());
                        if (window > 0) events.Report(new ContextWindowEvent(window));
                    }
                    // If you just wrote something, carry on: it will handle it and give another final answer. Safety net:
                    // if after the answer it neither confirms your message nor writes anything for 20 s, it is taken as read.
                    if (!_liveSent.IsEmpty)
                    {
                        long at = Interlocked.Read(ref lastLine);
                        _ = Task.Delay(TimeSpan.FromSeconds(20)).ContinueWith(_ =>
                        {
                            if (Interlocked.Read(ref lastLine) == at) _liveSent.Clear();
                        });
                    }
                    _sessionId = Str(root, "session_id") ?? _sessionId;
                    if (root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True)
                        events.Report(new ErrorEvent(Str(root, "result") ?? Loc.T("Claude Code finished with an error.")));
                    break;
            }
        }

        var session = EnsureSession(args, req, events, unprompted);
        List<string> early;
        lock (session.Gate)
        {
            Volatile.Write(ref _turnActive, 1);
            early = [.. session.Pending]; // what arrived between messages, first
            session.Pending.Clear();
        }
        foreach (var line in early) Handle(line);
        bool exited = false;
        try
        {
            if (!unprompted)
            {
                _liveSent.Clear();
                if (!await session.WriteAsync(UserLine(prompt))) exited = true;
            }
            using var stop = ct.Register(() =>
            {
                // Stop: everything in this conversation stops (the next message resumes it with --resume).
                if (Interlocked.CompareExchange(ref _session, null, session) == session) session.Kill();
                lock (_subagentIds) { _subagentIds.Clear(); _commandIds.Clear(); _backgroundIds.Clear(); } // they no longer exist
            });
            var reader = session.Out.Reader;
            while (!exited)
            {
                // After the final answer (and with no pending messages from you), a few seconds of silence close the turn:
                // the process stays open, waiting for the next message or for whatever finishes in the background.
                // A turn with no message that never answers anything (only notices) also closes after a while.
                bool finished = lastWasResult && _liveSent.IsEmpty;
                var wait = reader.WaitToReadAsync(CancellationToken.None).AsTask();
                // Silence counts from the main agent's last output (subagents may keep writing).
                var since = DateTime.Now - lastMainLine;
                var idle = finished ? TimeSpan.FromSeconds(3) - since
                         : unprompted && !sawAssistant ? TimeSpan.FromSeconds(15) - since
                         : Timeout.InfiniteTimeSpan;
                if (idle != Timeout.InfiniteTimeSpan)
                {
                    if (idle <= TimeSpan.Zero) break;
                    if (await Task.WhenAny(wait, Task.Delay(idle)) != wait) continue; // look again: if it is still silent, it's over
                }
                if (!await wait) { exited = true; break; }
                while (reader.TryRead(out var line)) { Interlocked.Exchange(ref lastLine, DateTime.Now.Ticks); Handle(line); }
            }
        }
        finally { Volatile.Write(ref _turnActive, 0); }
        ct.ThrowIfCancellationRequested();

        if (exited)
        {
            // It has closed (or never started): the next message reopens it with --resume.
            Interlocked.CompareExchange(ref _session, null, session);
            lock (_subagentIds) { _subagentIds.Clear(); _commandIds.Clear(); _backgroundIds.Clear(); }
        }

        // The time, once and at the end (a turn can have more than one final answer).
        if (gotResult)
        {
            events.Report(new DoneEvent(Loc.F("Claude Code · {0:0} s", (DateTime.Now - started).TotalSeconds) +
                (context + tokOut > 0 ? " · " + TokenSummary(context, tokIn + tokCacheWrite, tokOut) : "")));
        }
        else if (exited)
        {
            string err;
            lock (session.StdErr) err = session.StdErr.ToString().Trim();
            int code = 0;
            try { code = session.Proc.ExitCode; } catch { /* sin código */ }
            events.Report(new ErrorEvent(
                Loc.F("Claude Code finished without an answer (code {0}). ", code) +
                (err.Length > 0 ? err : Loc.T("Are you signed in? Press “Agents…” → Claude Code → “Sign in”."))));
        }
    }

    private static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private bool IsBackground(string id) { lock (_subagentIds) return _backgroundIds.Contains(id); }

    private void MarkBackground(string id, Action<AgentEvent> report)
    {
        lock (_subagentIds) if (!_backgroundIds.Add(id)) return;
        report(new SubagentBackgroundEvent(id));
    }

    /// <summary>task_notification from a background subagent: it has finished (with its summary). Null if it isn't one.</summary>
    private SubagentDoneEvent? BackgroundFinished(JsonElement root)
    {
        if (Str(root, "tool_use_id") is not { } id) return null;
        lock (_subagentIds)
        {
            if (!_backgroundIds.Remove(id)) return null;
            _subagentIds.Remove(id);
        }
        var status = Str(root, "status");
        return new SubagentDoneEvent(id, Str(root, "summary") ?? "", status is not null && status != "completed");
    }

    /// <summary>
    /// Between messages: what a subagent writes (or the notice that a background one finished), as events for
    /// «Agents». Null if the line is from the main agent or the system: the next turn reads that one.
    /// </summary>
    private List<AgentEvent>? IdleEvents(string line, string wd)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(line).RootElement; }
        catch (JsonException) { return null; }
        var type = Str(root, "type");
        if (type == "system")
            return Str(root, "subtype") == "task_notification" && BackgroundFinished(root) is { } fin ? [fin] : null;
        if (Str(root, "parent_tool_use_id") is not { } parent) return null;

        var list = new List<AgentEvent>();
        if (!root.TryGetProperty("message", out var msg) || !msg.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array) return list;
        if (type == "assistant")
        {
            if (msg.TryGetProperty("usage", out var usage) && (Str(msg, "id") is not { } mid || _idleCounted.Add(mid)))
            {
                long Num(string n) => usage.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                list.Add(new UsageEvent(parent, Num("input_tokens"), Num("output_tokens"),
                    Num("cache_read_input_tokens"), Num("cache_creation_input_tokens")));
            }
            foreach (var block in content.EnumerateArray())
                switch (Str(block, "type"))
                {
                    case "text" when Str(block, "text") is { Length: > 0 } st:
                        list.Add(new SubagentActivityEvent(parent, st.Trim(), IsText: true));
                        break;
                    case "tool_use":
                        list.Add(new SubagentActivityEvent(parent, Describe(Str(block, "name") ?? Loc.T("tool"),
                            block.TryGetProperty("input", out var si) ? si : default, wd), IsText: false));
                        break;
                }
        }
        else if (type == "user")
            foreach (var b in content.EnumerateArray())
            {
                if (Str(b, "type") != "tool_result") continue;
                if (Str(b, "tool_use_id") is { } rid) lock (_subagentIds) _commandIds.Remove(rid);
                if (b.TryGetProperty("is_error", out var isErr) && isErr.ValueKind == JsonValueKind.True)
                    list.Add(new SubagentActivityEvent(parent, Loc.T("↳ failed: ") + FirstLine(ToolResultText(b)), IsText: false));
            }
        return list;
    }

    /// <summary>Is this the main agent writing an answer (not a subagent, not a system notice)?</summary>
    private static bool IsMainReply(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            return Str(r, "type") == "assistant" && Str(r, "parent_tool_use_id") is null;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// This conversation's claude.exe: the one already open or a new one (which resumes the conversation with --resume).
    /// Changing mode, model or effort forces opening another: the chat says so if that cuts something in the background.
    /// </summary>
    private Session EnsureSession(List<string> args, TurnRequest req, IProgress<AgentEvent> events, bool unprompted)
    {
        var key = string.Join("\u0001", args);
        var current = _session;
        if (current is not null && current.Alive && current.Key == key) return current;
        if (unprompted && current is not null) return current; // a late notice: read whatever is left, without opening another

        if (current is not null && current.Alive)
        {
            bool busy;
            lock (_subagentIds) busy = _subagentIds.Count > 0 || _commandIds.Count > 0;
            if (busy)
                events.Report(new ActivityEvent(Loc.T("Claude Code restarts to use the new mode or model: whatever it had running in the background is cut off.")));
            current.Kill();
            lock (_subagentIds) { _subagentIds.Clear(); _commandIds.Clear(); _backgroundIds.Clear(); }
        }

        var launch = new List<string>(args);
        if (_sessionId is not null) { launch.Add("--resume"); launch.Add(_sessionId); }
        var output = System.Threading.Channels.Channel.CreateUnbounded<string>(new() { SingleReader = false });
        var stderr = new System.Text.StringBuilder();
        var proc = ProcessRunner.StartPersistent(exePath, launch, req.WorkingDirectory, AdditionalDirsEnv(req), output.Writer, stderr);
        var session = new Session { Proc = proc, Key = key, Out = output, StdErr = stderr, Wd = req.WorkingDirectory };
        _session = session;
        BackgroundProcesses.AddSession(proc, req.WorkingDirectory); // whatever it starts (a server) shows under «running»

        // Between messages: if it writes something without being asked (a background subagent or command finished),
        // raise it so it shows in the chat.
        _ = Task.Run(async () =>
        {
            try
            {
                while (await output.Reader.WaitToReadAsync())
                {
                    if (_session != session) return;
                    bool speaks = false;
                    lock (session.Gate)
                        while (Volatile.Read(ref _turnActive) == 0 && output.Reader.TryRead(out var line))
                        {
                            // Background subagents' output shows in «Agents» right away, without waiting for the next turn.
                            if (IdleEvents(line, session.Wd) is { } evs)
                            {
                                foreach (var ev in evs) IdleEvent?.Invoke(ev);
                                continue;
                            }
                            session.Pending.Enqueue(line);
                            speaks |= IsMainReply(line);
                        }
                    // Only if the main agent starts answering (not for every line of a subagent that is still working).
                    if (speaks) UnpromptedOutput?.Invoke();
                    await Task.Delay(300);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.Threading.Channels.ChannelClosedException) { }
        });
        return session;
    }

    /// <summary>The text of an echoed user message (not a tool result); null if it isn't one.</summary>
    private static string? ReplayedText(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var m) || !m.TryGetProperty("content", out var c)) return null;
        if (c.ValueKind == JsonValueKind.String) return c.GetString();
        if (c.ValueKind != JsonValueKind.Array) return null;
        var sb = new System.Text.StringBuilder();
        foreach (var b in c.EnumerateArray())
        {
            var t = Str(b, "type");
            if (t == "tool_result") return null;
            if (t == "text") sb.Append(Str(b, "text"));
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static bool Same(string a, string b) =>
        string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal) || b.Trim().StartsWith(a.Trim(), StringComparison.Ordinal);

    /// <summary>«context 45k · 12k new · 1.2k written» (re-reads from cache aren't counted: misleading, since even a lot is cheap).</summary>
    internal static string TokenSummary(long context, long fresh, long written) =>
        (context > 0 ? Loc.F("context {0} · ", Tokens(context)) : "") + Loc.F("{0} new · {1} written", Tokens(fresh), Tokens(written));

    /// <summary>12,345 → «12.3k»; 1,234,567 → «1.23M».</summary>
    internal static string Tokens(long n) =>
        n >= 1_000_000 ? $"{n / 1_000_000.0:0.##} M" : n >= 1000 ? $"{n / 1000.0:0.#} k" : n.ToString();

    private static string Describe(string tool, JsonElement input, string root)
    {
        string P(string name) => ProcessRunner.Rel(Str(input, name), root);
        return tool switch
        {
            "Read" => Loc.F("Read {0}", P("file_path")),
            "Edit" or "MultiEdit" => Loc.F("Edited {0}", P("file_path")),
            "Write" => Loc.F("Wrote {0}", P("file_path")),
            "NotebookEdit" => Loc.F("Edited {0}", P("notebook_path")),
            "Bash" or "PowerShell" => Loc.F("Ran: {0}", FirstLine(Str(input, "command"))),
            "Grep" => Loc.F("Searched for “{0}”", Str(input, "pattern")),
            "Glob" => Loc.F("Searched for files {0}", Str(input, "pattern")),
            "WebFetch" => Loc.F("Queried {0}", Str(input, "url")),
            "WebSearch" => Loc.F("Searched the web for “{0}”", Str(input, "query")),
            "TodoWrite" => Loc.T("Updated its task list"),
            "Task" or "Agent" => Loc.F("Started a subagent: {0}", Str(input, "description")),
            _ when tool.StartsWith($"mcp__{Services.AgentInstructions.ServerName}__", StringComparison.Ordinal) =>
                tool == $"mcp__{Services.AgentInstructions.ServerName}__explain_decision"
                    ? Loc.F("Explained in BooSight: {0}", Str(input, "title"))
                    : $"BooSight: {tool[$"mcp__{Services.AgentInstructions.ServerName}__".Length..]}",
            _ => tool,
        };
    }

    private static string ToolResultText(JsonElement b)
    {
        if (!b.TryGetProperty("content", out var c)) return "";
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind == JsonValueKind.Array)
            foreach (var x in c.EnumerateArray())
                if (Str(x, "text") is { } t) return t;
        return "";
    }

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static string FirstLine(string? s)
    {
        s = (s ?? "").Trim();
        var i = s.IndexOfAny(['\r', '\n']);
        var line = i >= 0 ? s[..i] + Loc.T(" …") : s;
        return line.Length > 140 ? line[..140] + Loc.T("…") : line;
    }
}
