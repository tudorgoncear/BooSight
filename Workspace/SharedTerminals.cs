using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Boo.Services;
using Boo.Views;

namespace Boo.Workspace;

/// <summary>What a terminal tool returns to the AI.</summary>
public sealed record TerminalToolResult(string Text, bool IsError = false);

/// <summary>
/// The terminals the developer shares with the AI (the terminal_* MCP tools), for the cases where the AI has no access
/// of its own: an SSH session the developer signed in to with their password or 2FA, a sudo prompt.
/// Nothing is shared by default: the developer picks the terminal and the mode in the terminal panel and can stop
/// sharing with one click; every call checks the state at that moment. The AI only sees what came out after sharing,
/// never a password (terminals don't echo it, and BooSight refuses to type while a password prompt is showing), and in
/// «read and write» each command is shown to the developer before it's sent. Every command goes to an audit log.
/// Everything here runs on the UI thread.
/// </summary>
public static partial class SharedTerminals
{
    private sealed record Entry(TerminalSession Session, Window Window, string Project);
    private static readonly List<Entry> Open = [];

    /// <summary>How long «Accept all» lasts.</summary>
    public const int ApproveAllMinutes = 15;
    /// <summary>The audit log: one JSON line per command the AI sent (or tried to send).</summary>
    public static string AuditPath => AppPaths.In("terminal-audit.log");

    internal static void Register(TerminalSession session, Window window, string project) => Open.Add(new(session, window, project));

    internal static void Unregister(TerminalSession session)
    {
        session.Share = TerminalShare.None;
        Open.RemoveAll(e => e.Session == session);
    }

    /// <summary>Shares (or stops sharing) a terminal. Only what comes out from now on is visible to the AI.</summary>
    public static void SetShare(TerminalSession session, TerminalShare mode)
    {
        if (session.Control is not EasyWindowsTerminalControl.EasyTerminalControl term) return;
        if (mode != TerminalShare.None && session.Share == TerminalShare.None)
        {
            term.LogConPTYOutput = true; // needed to read it back
            session.ShareFrom = session.AgentCursor = Raw(session).Length;
        }
        session.ApproveAllUntil = default; // a new mode, a new decision
        session.Share = mode;
        BooLog.Info($"terminal {session.Id} shared: {mode}");
    }

    // ───────────── The tools ─────────────

    public static Task<TerminalToolResult> RunAsync(string tool, string? id, string? text, bool enter, int lines, string? untilRegex, int timeoutSeconds) =>
        Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            if (tool == "terminal_list") return List();
            if (Find(id) is not { } e)
                return new TerminalToolResult($"There's no terminal «{id}» open in BooSight. Use terminal_list.", true);
            if (!e.Session.IsShared) return NotShared(e.Session);
            return tool switch
            {
                "terminal_read" => Read(e.Session, lines),
                "terminal_send" => await SendAsync(e, text ?? "", enter),
                "terminal_wait" => await WaitAsync(e.Session, untilRegex, timeoutSeconds),
                _ => new TerminalToolResult($"Unknown tool: {tool}", true),
            };
        }).Task.Unwrap();

    private static Entry? Find(string? id) =>
        Open.FirstOrDefault(e => string.Equals(e.Session.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static TerminalToolResult NotShared(TerminalSession s) => new(
        $"Terminal {s.Id} («{s.Title}») isn't shared with you. Only the developer can share it: ask them to click «Share with AI» " +
        "in BooSight's terminal panel and pick «Read only» or «Read and write».", true);

    private static TerminalToolResult List()
    {
        if (Open.Count == 0) return new("There are no terminals open in BooSight.");
        var sb = new StringBuilder();
        foreach (var e in Open)
        {
            var s = e.Session;
            sb.Append($"{s.Id} · «{s.Title}» · project {e.Project} · ");
            sb.Append(s.Share switch
            {
                TerminalShare.Read => "shared: read only",
                TerminalShare.Write => "shared: read and write (the developer accepts each command)",
                _ => "not shared",
            });
            if (s.IsShared && Who(s) is { } who) sb.Append($" · {who}");
            sb.AppendLine();
        }
        if (Open.All(e => !e.Session.IsShared))
            sb.AppendLine("None is shared: ask the developer to click «Share with AI» in the terminal panel of the one you need.");
        return new(sb.ToString().TrimEnd());
    }

    private static TerminalToolResult Read(TerminalSession s, int lines)
    {
        var raw = Raw(s);
        s.AgentCursor = raw.Length;
        var all = Clean(raw[Math.Min(s.ShareFrom, raw.Length)..]);
        var shown = string.Join("\n", all.Split('\n').TakeLast(Math.Clamp(lines, 1, 400)));
        var head = $"{s.Id} «{s.Title}» · {(s.IsShareWrite ? "read and write" : "read only")}" + (Who(s) is { } w ? $" · {w}" : "");
        if (shown.Trim().Length == 0) shown = "(nothing has come out since the developer shared it)";
        return new($"{head}\n{shown}" + (AskingPassword(all) ? "\n\n" + PasswordNote : ""));
    }

    private static async Task<TerminalToolResult> SendAsync(Entry e, string text, bool enter)
    {
        var s = e.Session;
        if (s.Share != TerminalShare.Write)
            return new($"Terminal {s.Id} is shared read-only: you can't type in it. If you need to, ask the developer to share it with «Read and write».", true);
        if (text.Length == 0 && !enter) return new("Nothing to send.", true);
        if (s.Control is not EasyWindowsTerminalControl.EasyTerminalControl { ConPTYTerm: not null }) return new("That terminal has closed.", true);

        var before = Clean(Raw(s)[Math.Min(s.ShareFrom, Raw(s).Length)..]);
        if (AskingPassword(before))
        {
            Audit(e, text, "blocked: password prompt", "");
            AskDeveloperForPassword(e);
            return new(PasswordNote, true);
        }

        string approval;
        if (DateTime.Now < s.ApproveAllUntil) approval = $"accepted for the session (until {s.ApproveAllUntil:HH:mm})";
        else
        {
            int answer = Confirm(e, text);
            if (answer == 0)
            {
                Audit(e, text, "rejected", "");
                return new("The developer rejected the command. Don't send it again as is: ask them what they'd prefer.", true);
            }
            if (answer == 2) s.ApproveAllUntil = DateTime.Now.AddMinutes(ApproveAllMinutes);
            approval = answer == 2 ? $"accepted, and all until {s.ApproveAllUntil:HH:mm}" : "accepted";
        }
        // The dialog takes a while: maybe it stopped being shared or was closed meanwhile.
        if (s.Share != TerminalShare.Write || s.Control is not EasyWindowsTerminalControl.EasyTerminalControl { ConPTYTerm: { } pty })
            return new("The developer stopped sharing that terminal.", true);

        s.AgentCursor = Raw(s).Length;
        var payload = text.Replace("\r\n", "\n").Replace('\n', '\r') + (enter ? "\r" : "");
        try { pty.WriteToTerm(payload); }
        catch (Exception ex) { BooLog.Error("terminal_send", ex); return new("Couldn't write to the terminal: " + ex.Message, true); }

        var (output, state) = await CollectAsync(s, null, 10);
        Audit(e, text, approval, output);
        if (state == "password") AskDeveloperForPassword(e);
        return new(Describe(s, output, state));
    }

    private static async Task<TerminalToolResult> WaitAsync(TerminalSession s, string? untilRegex, int timeoutSeconds)
    {
        Regex? until = null;
        if (!string.IsNullOrWhiteSpace(untilRegex))
        {
            try { until = new Regex(untilRegex, RegexOptions.Multiline, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException ex) { return new("Invalid regular expression: " + ex.Message, true); }
        }
        var (output, state) = await CollectAsync(s, until, Math.Clamp(timeoutSeconds, 1, 300));
        if (state == "password" && Open.FirstOrDefault(x => x.Session == s) is { } e) AskDeveloperForPassword(e);
        return new(Describe(s, output, state));
    }

    /// <summary>
    /// Waits for what comes out after <see cref="TerminalSession.AgentCursor"/>: until <paramref name="until"/> appears,
    /// a prompt shows and nothing more comes out for a moment, a password is asked for, or time runs out.
    /// </summary>
    private static async Task<(string Output, string State)> CollectAsync(TerminalSession s, Regex? until, int timeoutSeconds)
    {
        var started = DateTime.Now;
        var lastChange = DateTime.Now;
        int lastLength = -1;
        string output = "";
        while (true)
        {
            if (!s.IsShared) return (output, "unshared");
            var raw = Raw(s);
            int from = Math.Min(Math.Max(s.AgentCursor, s.ShareFrom), raw.Length);
            output = Clean(raw[from..]);
            if (raw.Length != lastLength) { lastLength = raw.Length; lastChange = DateTime.Now; }
            bool quiet = DateTime.Now - lastChange > TimeSpan.FromMilliseconds(900);
            if (until is not null && Matches(until, output)) { s.AgentCursor = raw.Length; return (output, "matched"); }
            if (AskingPassword(output)) { s.AgentCursor = raw.Length; return (output, "password"); }
            if (until is null && quiet && LooksLikePrompt(output)) { s.AgentCursor = raw.Length; return (output, "prompt"); }
            if (until is null && output.Trim().Length == 0 && DateTime.Now - lastChange > TimeSpan.FromSeconds(2)
                && LooksLikePrompt(Clean(raw[Math.Min(s.ShareFrom, raw.Length)..]))) return (output, "idle");
            if (DateTime.Now - started > TimeSpan.FromSeconds(timeoutSeconds)) { s.AgentCursor = raw.Length; return (output, "timeout"); }
            await Task.Delay(250);
        }
    }

    private static bool Matches(Regex r, string text)
    {
        try { return r.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static string Describe(TerminalSession s, string output, string state)
    {
        var body = output.Trim().Length == 0 ? "(no output yet)" : Tail(output, 300);
        var note = state switch
        {
            "matched" => "The text you were waiting for came out.",
            "prompt" => "The command seems finished (the prompt is back).",
            "idle" => "Nothing new: the terminal is waiting at the prompt.",
            "password" => PasswordNote,
            "unshared" => "The developer stopped sharing this terminal: you no longer have access.",
            _ => "It's still running (or it's waiting for something): call terminal_wait to keep watching.",
        };
        return $"{s.Id} «{s.Title}»\n{body}\n\n{note}";
    }

    private const string PasswordNote =
        "The terminal is asking for a password. You never type passwords: BooSight has asked the developer to type it in the " +
        "terminal. Call terminal_wait to see what happens after.";

    // ───────────── The developer's side ─────────────

    /// <summary>0 = reject, 1 = send, 2 = send and accept all for a while.</summary>
    private static int Confirm(Entry e, string text)
    {
        var code = new TextBlock
        {
            Text = text.Length == 0 ? Loc.T("(just Enter)") : text, TextWrapping = TextWrapping.Wrap, FontSize = 13,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        };
        code.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        return BooDialog.Show(e.Window, DialogTone.Warning, Loc.F("The AI wants to type in «{0}»", e.Session.Title),
            Loc.T("It will be sent exactly like this, with your session in that terminal. Check it before accepting."),
            [
                new(Loc.F("Accept all for {0} min", ApproveAllMinutes), 2, DialogButtonKind.Quiet),
                new(Loc.T("Reject"), 0),
                new(Loc.T("Send"), 1, DialogButtonKind.Primary),
            ],
            BooDialog.Well(code), cancelResult: 0, width: 540);
    }

    /// <summary>The terminal waits for a password: the developer types it, never the AI.</summary>
    private static void AskDeveloperForPassword(Entry e)
    {
        SystemNotifier.ShowNotice(Loc.T("The terminal is asking for a password"),
            Loc.F("The AI is working in «{0}». Type the password yourself in BooSight's terminal: the AI doesn't see it.", e.Session.Title),
            () => { e.Window.Activate(); e.Session.Control.Focus(); });
    }

    private static void Audit(Entry e, string text, string approval, string output)
    {
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                project = e.Project,
                terminal = e.Session.Id,
                title = e.Session.Title,
                host = Who(e.Session),
                command = text,
                approval,
                output = Tail(output, 80),
            });
            Directory.CreateDirectory(AppPaths.DataDir);
            File.AppendAllText(AuditPath, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { BooLog.Error("terminal audit", ex); }
    }

    // ───────────── Reading the terminal ─────────────

    private static string Raw(TerminalSession s)
    {
        try { return (s.Control as EasyWindowsTerminalControl.EasyTerminalControl)?.ConPTYTerm?.GetConsoleText(false) ?? ""; } // with its VT codes: they carry the line breaks
        catch (Exception ex) { BooLog.Error("read terminal", ex); return ""; }
    }

    [GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(\x07|\x1b\\)|\x1b[()][0-9A-Za-z]|\x1b[=>78DEHM]")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"\x1b\[(\d*)C")]
    private static partial Regex CursorForward();

    [GeneratedRegex(@"\x1b\[\d*(;\d*)?[Hf]")]
    private static partial Regex CursorTo();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankRun();

    /// <summary>Plain text: no colours or escape sequences, and each line as it ended up (a «\r» rewrites it).</summary>
    private static string Clean(string raw)
    {
        // ConPTY often moves the cursor instead of writing line breaks: a jump is a new line, a step forward is spaces.
        var text = CursorForward().Replace(raw, m => new string(' ', int.TryParse(m.Groups[1].Value, out var n) ? Math.Min(n, 200) : 1));
        text = CursorTo().Replace(text, "\n");
        text = Ansi().Replace(text, "");
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l =>
        {
            var parts = l.Split('\r');
            var last = parts.LastOrDefault(p => p.Length > 0) ?? "";
            // Secrets are masked line by line: a prompt that ends in «Password:» stays as is (it's how a prompt is recognised).
            return WorkspaceViewModel.MaskChatSecrets(new string(last.Where(c => c == '\t' || !char.IsControl(c)).ToArray()).TrimEnd());
        });
        return BlankRun().Replace(string.Join("\n", lines), "\n\n").Trim('\n');
    }

    private static string Tail(string text, int lines) => string.Join("\n", text.Split('\n').TakeLast(lines));

    private static string LastLine(string text) => text.TrimEnd('\n', ' ').Split('\n').LastOrDefault() ?? "";

    [GeneratedRegex(@"(?i)(password|passphrase|contraseña|clave|\bpin\b|verification code|one-time|otp|2fa|token)[^\n]{0,60}[:：]\s*$")]
    private static partial Regex PasswordPrompt();

    private static bool AskingPassword(string text) => PasswordPrompt().IsMatch(LastLine(text));

    [GeneratedRegex(@"([\$#>%❯»]|\]\s*[\$#])\s*$")]
    private static partial Regex Prompt();

    private static bool LooksLikePrompt(string text) => Prompt().IsMatch(LastLine(text));

    [GeneratedRegex(@"\b([a-z_][a-z0-9_.-]{0,31})@([A-Za-z0-9][A-Za-z0-9.-]{0,62})[:\s]")]
    private static partial Regex UserHost();

    /// <summary>«root@server» from the latest prompt, if it shows one.</summary>
    private static string? Who(TerminalSession s)
    {
        var raw = Raw(s);
        var text = Clean(raw[Math.Min(s.ShareFrom, raw.Length)..]);
        var m = UserHost().Matches(Tail(text, 40));
        return m.Count > 0 ? $"{m[^1].Groups[1].Value}@{m[^1].Groups[2].Value}" : null;
    }
}
