using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Boo.Services;

namespace Boo.Ai;

/// <summary>
/// Any terminal agent configured by the user (Gemini CLI, Copilot CLI, Aider, OpenCode, Qwen Code…).
/// There's no common output format, so the text is shown as is (without colour codes).
/// So that it remembers the conversation, BooSight resends the last exchanges with each message.
/// File changes show the same as with the others: BooSight compares the project before and after.
/// </summary>
public sealed partial class GenericCliProvider(CliAgent agent, string exePath) : IAiProvider
{
    private const int MaxHistory = 6;
    private const int MaxChars = 1500;
    private readonly List<(string User, string Assistant)> _history = [];

    public string Name => agent.Name;

    public void ResetConversation() => _history.Clear();

    public string? SaveState() =>
        _history.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(_history.Select(h => new[] { h.User, h.Assistant }));

    public void LoadState(string? state)
    {
        _history.Clear();
        if (string.IsNullOrWhiteSpace(state)) return;
        try
        {
            foreach (var pair in System.Text.Json.JsonSerializer.Deserialize<string[][]>(state) ?? [])
                if (pair.Length == 2) _history.Add((pair[0], pair[1]));
        }
        catch (System.Text.Json.JsonException) { /* estado de otra versión: se empieza de cero */ }
    }

    /// <summary>Finds the command: absolute path or on the PATH.</summary>
    public static string? Resolve(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.Trim().Trim('"');
        if (Path.IsPathRooted(command)) return File.Exists(command) ? command : null;
        return ProcessRunner.FindOnPath(Path.HasExtension(command) ? Path.GetFileNameWithoutExtension(command) : command);
    }

    public async Task RunTurnAsync(TurnRequest req, IProgress<AgentEvent> events, CancellationToken ct)
    {
        // Images: there's no common way to pass them to any agent; their paths go in the message.
        var prompt = WithHistory(req.ImageList.Count > 0 ? req.Prompt + Workspace.Attachments.PromptNote(req.ImageList) : req.Prompt);
        string? promptFile = null;
        var started = DateTime.Now;
        var output = new StringBuilder();
        var pending = new StringBuilder();

        void Flush()
        {
            var block = pending.ToString().Trim();
            pending.Clear();
            if (block.Length > 0) events.Report(new TextEvent(block));
        }

        try
        {
            var modeArgs = req.Mode switch
            {
                PermissionMode.ReadOnly => agent.ReadOnlyArgs,
                PermissionMode.Full => agent.FullArgs,
                _ => agent.EditArgs,
            };

            bool viaArgument = agent.Arguments.Contains("{prompt}") || agent.Arguments.Contains("{promptfile}");
            if (agent.Arguments.Contains("{promptfile}"))
            {
                promptFile = Path.Combine(Path.GetTempPath(), $"boo-prompt-{Guid.NewGuid():N}.txt");
                await File.WriteAllTextAsync(promptFile, prompt, new UTF8Encoding(false), ct);
            }

            bool isBatch = exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var args = new List<string>();
            foreach (var token in Tokenize(agent.Arguments))
            {
                switch (token)
                {
                    case "{modo}": args.AddRange(Tokenize(modeArgs)); break;
                    case "{prompt}": args.Add(isBatch ? SafeForCmd(prompt) : prompt); break;
                    case "{promptfile}": args.Add(promptFile!); break;
                    default: args.Add(token); break;
                }
            }

            ApplyModel(agent, args, req.Model);
            var (exit, stderr) = await ProcessRunner.RunAsync(exePath, args, req.WorkingDirectory,
                viaArgument ? "" : prompt,
                line =>
                {
                    var clean = Ansi().Replace(line, "").TrimEnd();
                    output.AppendLine(clean);
                    // Shown in chunks: each paragraph is a message.
                    if (clean.Length == 0) Flush();
                    else pending.AppendLine(clean);
                    if (pending.Length > 4000) Flush();
                }, ct);

            Flush();

            if (exit != 0)
                events.Report(new ErrorEvent((Loc.F("{0} exited with code {1}.", agent.Name, exit) + " " + Ansi().Replace(stderr, "").Trim()).Trim()));
            else if (output.ToString().Trim().Length == 0 && stderr.Length > 0)
                events.Report(new TextEvent(Ansi().Replace(stderr, "").Trim())); // some CLIs write their answer to stderr

            _history.Add((Cap(req.Prompt), Cap(output.ToString().Trim())));
            if (_history.Count > MaxHistory) _history.RemoveAt(0);
            events.Report(new DoneEvent($"{agent.Name} · {(DateTime.Now - started).TotalSeconds:0} s"));
        }
        finally
        {
            if (promptFile is not null) try { File.Delete(promptFile); } catch { /* da igual */ }
        }
    }

    public static string ModelFlagFor(CliAgent a)
    {
        if (a.ModelFlag is not null) return a.ModelFlag.Trim();
        return Path.GetFileNameWithoutExtension(a.Command.Trim().Trim((char)34)).ToLowerInvariant() switch
        {
            "gemini" or "qwen" or "copilot" or "aider" or "opencode" or "cursor-agent" when
                !Tokenize(a.Arguments).Any(t => t is "--model" or "-m" || t.StartsWith("--model=")) => "--model",
            _ => ""
        };
    }

    public static bool ValidModel(string id) =>
        Regex.IsMatch(id, @"\A[a-zA-Z0-9_][a-zA-Z0-9_./:+@#-]{0,255}\z");

    public static void ApplyModel(CliAgent a, List<string> args, string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        var flag = ModelFlagFor(a);
        if (!Regex.IsMatch(flag, @"\A--?[a-zA-Z0-9][a-zA-Z0-9_-]*\z") || !ValidModel(id))
            throw new ArgumentException(Loc.T("Check the parameter and the model identifier."));
        int pos = Path.GetFileNameWithoutExtension(a.Command).Equals("opencode", StringComparison.OrdinalIgnoreCase)
            && args.FirstOrDefault() == "run" ? 1 : 0;
        args.InsertRange(pos, [flag, id]);
    }

    public static async Task<string[]> DiscoverModelsAsync(string exe, string root, bool cursor)
    {
        var ids = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var (exit, _) = await ProcessRunner.RunAsync(exe, [cursor ? "--list-models" : "models"], root, "", line =>
        {
            var text = Ansi().Replace(line, "").Trim();
            var id = cursor ? Regex.Match(text, @"^(\S+)\s+[-–—]\s+").Groups[1].Value : text;
            if (ValidModel(id) && (cursor || id.Contains("/"))) ids.Add(id);
        }, timeout.Token);
        return exit == 0 ? ids.Distinct().ToArray() : [];
    }

    private string WithHistory(string prompt)
    {
        if (_history.Count == 0) return prompt;
        var sb = new StringBuilder(Loc.T("Earlier conversation in this session (so you have context):\n\n"));
        foreach (var (u, a) in _history) sb.Append("User: ").AppendLine(u).Append("You: ").AppendLine(a).AppendLine();
        sb.AppendLine("New message from the user:").Append(prompt);
        return sb.ToString();
    }

    private static string Cap(string s) => s.Length <= MaxChars ? s : s[..MaxChars] + Loc.T(" …");

    /// <summary>
    /// CLIs installed with npm are .cmd files and go through cmd.exe, which interprets quotes, % and line breaks.
    /// They are neutralised so the message arrives whole and no command can sneak in.
    /// </summary>
    private static string SafeForCmd(string s) => s
        .Replace("\r\n", " ⏎ ").Replace('\n', ' ').Replace('\r', ' ')
        .Replace('"', '\'').Replace("%", "％").Replace("^", "ˆ").Replace("!", "ǃ");

    /// <summary>Splits the template into arguments, respecting quotes.</summary>
    public static List<string> Tokenize(string s)
    {
        var result = new List<string>();
        var cur = new StringBuilder();
        bool quoted = false, any = false;
        foreach (var ch in s ?? "")
        {
            if (ch == '"') { quoted = !quoted; any = true; continue; }
            if (char.IsWhiteSpace(ch) && !quoted)
            {
                if (cur.Length > 0 || any) result.Add(cur.ToString());
                cur.Clear(); any = false;
                continue;
            }
            cur.Append(ch);
        }
        if (cur.Length > 0 || any) result.Add(cur.ToString());
        return result;
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])")]
    private static partial Regex Ansi();
}

/// <summary>
/// Templates for known agents. They're a starting point: these CLIs' parameters change
/// between versions, so the dialog lets you review (and test) them before use.
/// </summary>
public static class CliAgentPresets
{
    public static readonly IReadOnlyList<CliAgent> All =
    [
        // Codex is OpenAI's agent; BooSight uses it with its own adapter (CodexProvider), not as generic text.
        new() { Name = Loc.T("Codex (OpenAI · ChatGPT)"), Command = "codex", Arguments = "exec --skip-git-repo-check {modo} -",
                EditArgs = "--sandbox workspace-write", ReadOnlyArgs = "--sandbox read-only", FullArgs = "--dangerously-bypass-approvals-and-sandbox" },
        new() { Name = Loc.T("Gemini CLI"), Command = "gemini", Arguments = "{modo}",
                EditArgs = "--approval-mode auto_edit", FullArgs = "--yolo", ReadOnlyArgs = "" },
        new() { Name = Loc.T("GitHub Copilot CLI"), Command = "copilot", Arguments = "-p {prompt} {modo}",
                EditArgs = "--allow-tool write", FullArgs = "--allow-all-tools", ReadOnlyArgs = "" },
        new() { Name = Loc.T("Aider"), Command = "aider", Arguments = "--message-file {promptfile} --yes-always --no-auto-commits --no-pretty {modo}",
                EditArgs = "", FullArgs = "", ReadOnlyArgs = "--dry-run" },
        new() { Name = "OpenCode", Command = "opencode", Arguments = "run {prompt}" },
        new() { Name = Loc.T("Cursor CLI"), Command = "cursor-agent", Arguments = "-p {prompt} --output-format text {modo}",
                EditArgs = "--force", FullArgs = "--force", ReadOnlyArgs = "" },
        new() { Name = Loc.T("Qwen Code"), Command = "qwen", Arguments = "{modo}",
                EditArgs = "--approval-mode auto_edit", FullArgs = "--yolo", ReadOnlyArgs = "" },
        new() { Name = Loc.T("Other"), Command = "", Arguments = "{prompt}" },
    ];

    /// <summary>How to install each known agent (shown when it isn't on the PC).</summary>
    public static string? InstallHint(string command) => command.Trim().ToLowerInvariant() switch
    {
        "codex" => Loc.T("Install it with “npm install -g @openai/codex” and run “codex” once in the terminal to sign in with your ChatGPT account."),
        "gemini" => Loc.T("Install it with “npm install -g @google/gemini-cli” and run “gemini” once to sign in with your Google account."),
        "copilot" => Loc.T("Install it with “npm install -g @github/copilot” and run “copilot” once to sign in with GitHub."),
        "opencode" => Loc.T("Install it with “npm install -g opencode-ai”."),
        "qwen" => Loc.T("Install it with “npm install -g @qwen-code/qwen-code”."),
        "aider" => Loc.T("Install it with “python -m pip install aider-install” and then “aider-install”."),
        "cursor-agent" => Loc.T("Follow the instructions at cursor.com/cli."),
        _ => null,
    };

    public static CliAgent Clone(CliAgent a) => new()
    {
        Name = a.Name, Command = a.Command, Arguments = a.Arguments,
        ModelFlag = a.ModelFlag, Models = a.Models,
        EditArgs = a.EditArgs, ReadOnlyArgs = a.ReadOnlyArgs, FullArgs = a.FullArgs,
    };
}
