#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Boo.Services;

/// <summary>
/// Development build only (bin\Debug): BooSight does what's asked in %LocalAppData%\BooSight\dev-request.txt
/// and leaves the result in %LocalAppData%\BooSight\dev\. It's for testing BooSight without touching anyone's screen:
/// screenshots of its own windows (nothing behind them), opening a project or a file, the palette,
/// searches, and rebuilding itself. One command per line, for example:
///   project C:\path         open file.cs 120          palette text      find text      find-project text
///   wait 800                capture name              close-popups      build
/// </summary>
public static class DevHook
{
    private const string Request = "dev-request.txt";
    private static FileSystemWatcher? _watcher;
    private static string _dir = "";
    private static int _busy;

    public static void Start(string dataDir)
    {
        _dir = dataDir;
        _watcher = new FileSystemWatcher(dataDir, Request) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite, EnableRaisingEvents = true };
        _watcher.Created += (_, _) => Kick();
        _watcher.Changed += (_, _) => Kick();
        _watcher.Renamed += (_, _) => Kick();
        if (File.Exists(Path.Combine(dataDir, Request))) Kick();
    }

    private static void Kick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            try { await RunAsync(); }
            catch (Exception ex) { Write(["ERROR " + ex]); }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
                // a request that arrived while this one ran was ignored (busy): pick it up now
                if (File.Exists(Path.Combine(_dir, Request))) Kick();
            }
        });
    }

    private static async Task RunAsync()
    {
        var file = Path.Combine(_dir, Request);
        await Task.Delay(250); // let it finish being written
        string[] lines;
        try { lines = await File.ReadAllLinesAsync(file); File.Delete(file); }
        catch (IOException) { return; }

        var log = new List<string> { $"request {DateTime.Now:HH:mm:ss}" };
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var cut = line.IndexOf(' ');
            var cmd = (cut < 0 ? line : line[..cut]).ToLowerInvariant();
            var arg = cut < 0 ? "" : line[(cut + 1)..].Trim();
            try
            {
                switch (cmd)
                {
                    case "wait": await Task.Delay(int.TryParse(arg, out var ms) ? Math.Clamp(ms, 0, 30000) : 500); break;
                    case "project":
                        (Application.Current.MainWindow?.DataContext as ViewModels.MainViewModel)?.OpenWorkspaceAt(arg);
                        await Task.Delay(1500);
                        break;
                    case "open":
                    {
                        var parts = arg.Split(' ');
                        int.TryParse(parts.Length > 1 ? parts[^1] : "", out var ln);
                        var path = ln > 0 ? string.Join(' ', parts[..^1]) : arg;
                        Ws()?.DevOpen(path, ln);
                        await Task.Delay(600);
                        break;
                    }
                    case "palette": Ws()?.OpenPalette(arg); await Task.Delay(400); break;
                    case "theme": Themes.ThemeManager.Choose(arg); await Task.Delay(600); break;
                    case "chat": Ws()?.DevSend(arg); await Task.Delay(500); break;
                    case "mode": Ws()?.DevMode(arg); break; // Edit, ReadOnly, Full
                    case "chat-read":
                        log.Add("busy: " + (Ws()?.DevBusy == true));
                        foreach (var l in Ws()?.DevChat(int.TryParse(arg, out var n) ? n : 10) ?? []) log.Add("  " + (l.Length > 300 ? l[..300] + "…" : l));
                        break;
                    case "processes":
                        // The process tree hanging from this BooSight (to check no extra claude.exe are left).
                        try
                        {
                            using var q = new System.Management.ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, CreationDate FROM Win32_Process");
                            var rows = q.Get().Cast<System.Management.ManagementObject>()
                                .Select(o => (Pid: Convert.ToInt32(o["ProcessId"]), Parent: Convert.ToInt32(o["ParentProcessId"]), Name: o["Name"] as string ?? "?"))
                                .ToList();
                            void Walk(int pid, int depth)
                            {
                                foreach (var c in rows.Where(r => r.Parent == pid))
                                {
                                    log.Add(new string(' ', depth * 2) + $"{c.Name}#{c.Pid}");
                                    if (depth < 6) Walk(c.Pid, depth + 1);
                                }
                            }
                            log.Add($"BooSight#{Environment.ProcessId}");
                            Walk(Environment.ProcessId, 1);
                            log.Add("all claude.exe / PING.EXE on the machine:");
                            foreach (var r in rows.Where(r => r.Name is "claude.exe" or "PING.EXE"))
                                log.Add($"  {r.Name}#{r.Pid} ← {rows.FirstOrDefault(x => x.Pid == r.Parent).Name ?? "?"}#{r.Parent}");
                        }
                        catch (Exception ex) { log.Add("processes: " + ex.Message); }
                        break;
                    case "window":
                    {
                        // No ShowDialog (it would block this): just to see and capture them.
                        var main = (ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext;
                        if (arg == "glossary") { main.ShowGlossaryCommand.Execute(null); break; }
                        Window? w = arg switch
                        {
                            "agents" => new Views.CliAgentsWindow(main.Settings),
                            "apis" => new Views.ApiEndpointsWindow(main.Settings),
                            "new-project" => new Views.NewProjectWindow(main.Settings),
                            "new-workspace" => new Views.NewSpaceWindow(main.Settings),
                            "rules" => new Views.SetupWindow(new ViewModels.SetupViewModel(main.Settings, main.Store)),
                            "account" => new Views.AccountWindow(null),
                            "models" => new Views.ModelStoreWindow(_ => Task.CompletedTask, _ => { }),
                            "architecture" when Ws() is { } wsw => new Workspace.ArchitectureWindow((Workspace.WorkspaceViewModel)wsw.DataContext),
                            _ => null,
                        };
                        if (w is null) { log.Add("window: " + arg + " doesn't exist"); break; }
                        w.Show();
                        await Task.Delay(1200);
                        break;
                    }
                    case "size": // size 1600x1000: every window at that size (for identical screenshots)
                    {
                        var wh = arg.Split('x');
                        foreach (var w in Application.Current.Windows.OfType<Window>().Where(w => w.IsVisible).ToList())
                        {
                            w.WindowState = WindowState.Normal;
                            w.Width = double.Parse(wh[0]); w.Height = double.Parse(wh[1]);
                            w.Left = 40; w.Top = 40;
                        }
                        await Task.Delay(800);
                        break;
                    }
                    case "connect": (Ws()?.DataContext as Workspace.WorkspaceViewModel)?.ConnectToBooCommand.Execute(null); await Task.Delay(800); break;
                    case "home":
                    {
                        var main = (ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext;
                        if (arg == "explanations") main.ShowExplanationsCommand.Execute(null); else main.ShowHomeCommand.Execute(null);
                        Application.Current.MainWindow.Activate();
                        await Task.Delay(800);
                        break;
                    }
                    case "latest-explanation": // latest-explanation <project>: opens that project's most recent one
                    {
                        var main = (ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext;
                        var e = main.Store.Items.Where(x => string.Equals(x.Project, arg, StringComparison.OrdinalIgnoreCase)).OrderByDescending(x => x.CreatedAt).FirstOrDefault();
                        if (e is null) log.Add("there are no explanations for " + arg); else { main.ShowExplanation(e.Id); Application.Current.MainWindow.Activate(); }
                        await Task.Delay(900);
                        break;
                    }
                    case "ai-chat": ((MainWindow)Application.Current.MainWindow!).OpenChat(); await Task.Delay(2500); break;
                    case "close-windows":
                        foreach (var w in Application.Current.Windows.OfType<Window>().ToList())
                            if (w != Application.Current.MainWindow && w is not Workspace.WorkspaceWindow) w.Close();
                        break;
                    case "find": Ws()?.DevFind(arg); await Task.Delay(400); break;
                    case "find-project": Ws()?.DevSearchProject(arg); await Task.Delay(1500); break;
                    case "browser": Ws()?.OpenBrowser(string.IsNullOrEmpty(arg) ? "about:blank" : arg); await Task.Delay(2500); break;
                    case "close-project": foreach (var w in Application.Current.Windows.OfType<Workspace.WorkspaceWindow>().Where(w => !w.Embedded).ToList()) w.Close(); await Task.Delay(800); break;
                    case "gc": // like the collector whenever it wants: if a finaliser fails, BooSight closes here
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); GC.WaitForPendingFinalizers();
                        log.Add("gc done, still alive");
                        break;
                    case "close-popups": Ws()?.DevClosePopups(); await Task.Delay(200); break;
                    case "settings":
                        if (Ws() is { } ws) ws.OpenSettings(arg.Length > 0 ? arg : null);
                        else Views.SettingsWindow.Open(Application.Current.MainWindow,
                            ((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).Settings, null, arg.Length > 0 ? arg : null);
                        await Task.Delay(700);
                        break;
                    // Test problems, to see how they're reported and fixed (without really breaking anything)
                    case "notice-port":
                    {
                        var s = ((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).Settings;
                        var fake = new IOException($"Failed to bind to address http://127.0.0.1:{s.Current.Port}: address already in use.",
                            new System.Net.Sockets.SocketException(10048));
                        Troubles.Report(await Doctor.ServerFailedAsync(fake, s, () => Task.FromResult<Exception?>(null)));
                        await Task.Delay(300);
                        break;
                    }
                    case "notice-wsl":
                        Troubles.Report(await Doctor.CheckWslAsync(_ => { }) ?? new Trouble("wsl", "WSL works on this machine (test)."));
                        await Task.Delay(300);
                        break;
                    case "build-project": // build-project <csproj>: builds a project and says whether there are errors
                    {
                        var (code, output) = await RunHidden("dotnet", $"build \"{arg}\" -nologo -v q", Path.GetDirectoryName(arg)!, 300_000);
                        log.Add(code == 0 ? "built" : "ERROR:");
                        log.AddRange(output.Split('\n').Where(l => l.Contains(" error ", StringComparison.OrdinalIgnoreCase)).Distinct().Take(20));
                        break;
                    }
                    case "exec": // exec <exe> | <args>: runs it hidden and waits (60 s max); returns what it writes
                    {
                        var parts = arg.Split(" | ", 2);
                        var (code, output) = await RunHidden(parts[0], parts.Length > 1 ? parts[1] : "", Path.GetDirectoryName(parts[0])!, 60_000);
                        log.Add($"code {code}");
                        log.Add(output.Trim());
                        break;
                    }
                    case "launch": // launch <exe> | <args>: leaves it running (hidden) until «stop-launched» or until BooSight closes
                    {
                        var parts = arg.Split(" | ", 2);
                        var p = Process.Start(new ProcessStartInfo(parts[0], parts.Length > 1 ? parts[1] : "")
                        {
                            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(parts[0])!,
                        });
                        if (p is not null) Launched.Add(p);
                        log.Add(p is null ? "didn't start" : $"pid {p.Id}");
                        await Task.Delay(2500);
                        break;
                    }
                    case "stop-launched":
                        foreach (var p in Launched) try { p.Kill(true); } catch { }
                        Launched.Clear();
                        break;
                    case "account-status":
                    {
                        if (Accounts.Current is not { } a) log.Add("no account (no extension sets one)");
                        else log.Add($"session {a.SignedIn} · {a.Email} · plan {a.Plan} · until {a.ValidUntil:u} · " +
                                     $"cloud {a.Has(Boo.Extensibility.Features.CloudSync)} · team {a.Has(Boo.Extensibility.Features.TeamDecisions)}");
                        log.Add("extensions: " + string.Join(", ", Extensions.All.Select(x => x.Name)) +
                                " · commands: " + string.Join(", ", Extensions.Commands.Select(c => c.Id)));
                        break;
                    }
                    case "account-sign-out": Accounts.Current?.SignOut(); goto case "account-status";
                    case "extension": // extension <command id>
                        if (Extensions.Commands.FirstOrDefault(c => c.Id == arg) is { } extCmd) Extensions.Run(extCmd, Application.Current.MainWindow);
                        else log.Add("no such command " + arg);
                        await Task.Delay(3000);
                        break;
                    case "instructions": // what AIs receive when connecting (with the rules already migrated)
                        log.Add(AgentInstructions.ServerInstructions(((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).Settings.Current));
                        break;
                    case "task-title": log.Add(Boo.Workspace.WorkspaceViewModel.TaskTitleForAi(arg.Replace("\\n", "\n"), out var oculto) + (oculto ? "  [hidden]" : "")); break;
                    case "notice-info":
                        Troubles.Report(new Trouble("context:test",
                            "The OnlineShop Claude Code session is at 76% of the context: save the handoff and run /clear.",
                            "See what fills it", _ => Task.FromResult<string?>(null)) { IsInfo = true, AltLabel = "See the handoff", Alt = () => { } });
                        await Task.Delay(300);
                        break;
                    case "notice-ai": Ws()?.DevAgentError(arg); await Task.Delay(300); break;
                    case "handoff":
                        Handoffs.Add(arg, "Product listing with pagination done (CatalogService.ListAsync). Still needs testing with 0 products.",
                            "1. Category filter in Products.razor\n2. CatalogService tests", ["Services/CatalogService.cs", "Pages/Products.razor"], "Claude Code (test)");
                        await Task.Delay(300);
                        break;
                    case "handoff-view": Views.HandoffWindow.Open(Application.Current.MainWindow, arg); await Task.Delay(600); break;
                    case "handoff-take": log.Add("«" + Handoffs.TakeForNewSession(arg) + "»"); break;
                    case "tokens": Views.TokensWindow.Open(Application.Current.MainWindow, arg); await Task.Delay(1500); break;
                    case "claude-signin":
                        await Ai.ClaudeSignIn.CheckAsync();
                        log.Add($"sign-in notice: {Troubles.Active.FirstOrDefault(t => t.Id == Doctor.ClaudeSignInId)?.Message ?? "none"}");
                        break;
                    case "boo-usage": // what BooSight spends in that folder's last Claude Code session
                    {
                        var u = Ai.ClaudeSessions.Current(arg);
                        var b = u is null ? null : Ai.ClaudeSessions.AnalyzeBooSight(u.File);
                        log.Add(b is null ? "no session" : $"total ~{b.TotalTokens} tokens · added {b.AddedChars} chars in {b.AddedMessages} messages · " +
                            string.Join(" | ", b.Tools.Select(t => $"{t.Tool} {t.Calls}({t.SubagentCalls} sub) in {t.InputChars} out {t.OutputChars} img {t.ImageTokens}")));
                        break;
                    }
                    case "tokens-text":
                    {
                        var u = Ai.ClaudeSessions.Current(arg);
                        log.Add(u is null ? "no session" : $"{u.Percent:0.0}% {u.ContextTokens}/{u.ContextWindow} turns {u.Turns} base {u.BaseTokens} · " +
                            string.Join(" | ", u.Categories.Select(c => $"{c.Name} {c.Tokens}")) + " · TOP " + string.Join(" | ", u.TopItems.Take(6).Select(i => $"{i.Label} {i.Tokens}")));
                        break;
                    }
                    case "decisions":
                    {
                        var store = ((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).Store;
                        var sw = Stopwatch.StartNew();
                        var text = DecisionSearch.Format(await store.SearchAsync(null, arg, 5), arg);
                        log.Add($"({sw.ElapsedMilliseconds} ms, {text.Length} characters)\n" + text);
                        break;
                    }
                    case "nav":
                    {
                        // nav <tool> [json]: a browser tool as the AI would use it (size of what it returns)
                        var parts = arg.Split(' ', 2);
                        var args = parts.Length > 1 ? (System.Text.Json.Nodes.JsonNode.Parse(parts[1]) as System.Text.Json.Nodes.JsonObject ?? []) : [];
                        var r = await Server.BrowserTools.RunAsync(parts[0], args, null);
                        log.Add($"{parts[0]}: text {r.Text.Length} characters (≈{r.Text.Length / 4} tokens)" +
                                (r.Image is { } img ? $", image {img.Length / 1024} KB {ImageSize(img)}" : ", no image") + "\n" + (r.Text.Length > 1800 ? r.Text[..1800] + "…" : r.Text));
                        if (r.Image is { } shot) File.WriteAllBytes(Path.Combine(_dir, "dev", $"nav-{parts[0]}.{(r.Mime == "image/png" ? "png" : "jpg")}"), shot);
                        break;
                    }
                    case "run-list": if (Ws() is { } wr1) log.AddRange(await wr1.DevRunList()); break;
                    case "run-menu": if (Ws() is { } wr2) await wr2.DevRunMenu(); await Task.Delay(400); break;
                    case "run-pick": Ws()?.DevRunPick(int.Parse(arg)); break;
                    case "run": Ws()?.DevRun(); await Task.Delay(500); break;
                    case "run-one": Ws()?.DevRunOne(int.Parse(arg)); await Task.Delay(500); break;
                    case "run-fold": Ws()?.DevRunFold(); await Task.Delay(300); break;
                    case "new-file": case "new-folder": // new-file name [| relative folder]
                    {
                        var parts = arg.Split(" | ", 2);
                        Ws()?.DevNew(cmd == "new-folder", parts[0], parts.Length > 1 ? parts[1] : null); await Task.Delay(400); break;
                    }
                    case "rename": { var parts = arg.Split(" | ", 2); Ws()?.DevRename(parts[0], parts[1]); await Task.Delay(400); break; } // rename ruta | nombre
                    case "name-ok": log.Add(Ws()?.DevCommit() ?? "no window"); await Task.Delay(300); break;
                    case "name-cancel": Ws()?.DevCancel(); break;
                    case "split": Ws()?.DevSplit(arg); await Task.Delay(400); break; // split right|down [editor 0-3]
                    case "split-zone": Ws()?.DevSplitHint(arg); await Task.Delay(400); break; // the drag preview
                    case "move": Ws()?.DevMove(arg); await Task.Delay(400); break; // move <archivo> <editor 0-3>
                    case "panes": log.Add(Ws()?.DevPanes() ?? "no window"); break;
                    case "copy-log": // test copying from the AI's terminal: what ends up on the clipboard
                    {
                        var v = new Controls.AgentLogView();
                        v.AddTurnHeader("12:00 · Claude");
                        v.AddCommand("dotnet build \"Api.csproj\" -c Release", "Builds the API", false);
                        v.AddOutput("Build succeeded.\n0 errors", false);
                        var win = new Window { Content = v, Width = 500, Height = 300, ShowInTaskbar = false, Left = -2000, Top = -2000 };
                        win.Show();
                        await Task.Delay(300);
                        v.SelectAll();
                        System.Windows.Input.ApplicationCommands.Copy.Execute(null, v);
                        await Task.Delay(200);
                        var dobj = Clipboard.GetDataObject();
                        log.Add("formats: " + string.Join(", ", dobj?.GetFormats() ?? []));
                        var t = Clipboard.GetText();
                        foreach (var l in t.Split('\n')) log.Add("  «" + l.TrimEnd('\r') + "»  " + string.Join(" ", l.Take(6).Select(c => ((int)c).ToString("X4"))));
                        win.Close();
                        break;
                    }
                    case "terminal-new": Ws()?.DevNewTerminal(arg); await Task.Delay(3000); break;
                    case "save-later": // saves without waiting (if it asks something, the hook isn't blocked by the dialog)
                        _ = Application.Current.Dispatcher.BeginInvoke(() => Ws()?.DevSave()); await Task.Delay(1200); break;
                    case "dialogs":
                        foreach (var d in Application.Current.Windows.OfType<Views.BooDialog>()) log.Add($"  dialog: {d.Title} · {d.DevText}");
                        break;
                    case "perm": // perm list|allow|deny: the AI's permission requests in the chat
                        if (Ws()?.DataContext is Workspace.WorkspaceViewModel permVm)
                        {
                            var cards = permVm.Chat.OfType<Workspace.PermissionCard>().ToList();
                            if (arg == "allow" && cards.FirstOrDefault(c => c.IsPending) is { } ca) permVm.AllowPermissionCommand.Execute(ca);
                            else if (arg == "deny" && cards.FirstOrDefault(c => c.IsPending) is { } cd) permVm.DenyPermissionCommand.Execute(cd);
                            await Task.Delay(300);
                            foreach (var c in cards) log.Add($"  [{(c.IsPending ? "pending" : c.Result)}] {c.Request.ToolName} · {c.Title} · {c.Subject}");
                        }
                        break;
                    case "adr": log.Add(Ws()?.DevAdr() ?? "no window"); break;
                    case "type": log.Add(Ws()?.DevType(arg) ?? "no window"); await Task.Delay(300); break;
                    case "save": log.Add(Ws()?.DevSave() ?? "no window"); await Task.Delay(500); break;
                    case "doc": log.Add(Ws()?.DevDocState() ?? "no window"); break;
                    case "terminal-share": log.Add(Ws()?.DevTerminalShare(arg) ?? "no window"); break;
                    case "terminal-tool":
                    {
                        // terminal-tool <tool> [id] [text…]: a terminal tool as the AI would call it (terminal_send asks you first)
                        var parts = arg.Split(' ', 3);
                        var r = await Workspace.SharedTerminals.RunAsync(parts[0], parts.Length > 1 ? parts[1] : null, parts.Length > 2 ? parts[2] : null,
                            true, 40, parts[0] == "terminal_wait" && parts.Length > 2 ? parts[2] : null, 20);
                        log.Add((r.IsError ? "ERROR " : "") + r.Text);
                        break;
                    }
                    case "terminal-paste": log.Add(Ws()?.DevTerminalPaste(arg) ?? "no window"); await Task.Delay(1500); break;
                    case "terminal-paste-raw": log.Add(Ws()?.DevTerminalPasteRaw(arg) ?? "no window"); await Task.Delay(1500); break;
                    case "broken-folding": log.Add(Ws()?.DevBreakFolding() ?? "no window"); await Task.Delay(2500); log.Add("generators: " + Ws()?.DevFoldingState()); break;
                    case "codex-usage":
                    {
                        var cu = await Ai.CodexUsage.FetchAsync();
                        log.Add(cu is { } c ? $"from {c.At:dd/MM HH:mm}: " + string.Join(" · ", c.Limits.Select(l => $"{l.Label} {l.Percent}% {l.Resets}")) : "no Codex data");
                        break;
                    }
                    case "agent-error": // agent-error <provider> | <raw error>: how BooSight would explain it
                    {
                        var ae = arg.Split(" | ", 2);
                        var t = Doctor.FromAgentError(ae[1], ae[0], () => Task.CompletedTask, () => { }, () => Task.FromResult<string?>(null));
                        log.Add(t is null ? "  (not recognised: shown as is)" : $"  {t.Message} [{t.FixLabel}]");
                        break;
                    }
                    case "chat-stop": (Ws()?.DataContext as Workspace.WorkspaceViewModel)?.StopCommand.Execute(null); await Task.Delay(800); break;
                    case "providers":
                        if (Ws()?.DataContext is Workspace.WorkspaceViewModel pvm) log.Add(string.Join(" | ", pvm.Providers.Select(p => p.Name)) + " · selected: " + pvm.SelectedProvider?.Name);
                        break;
                    case "scrub": // scrub <text>: what a crash report or «Report a problem» would send of that text
                        log.Add("  " + CrashReports.Scrub(arg.Replace("\\n", "\n")));
                        break;
                    case "trust": // trust: trusts the open project's folder, as «Trust this folder» does
                        if (Ws()?.DataContext is Workspace.WorkspaceViewModel trustVm) { trustVm.TrustFolder(); await Task.Delay(2500); log.Add("restricted: " + trustVm.IsRestricted); }
                        break;
                    case "troubles": foreach (var t in Troubles.Active) log.Add($"  {t.Id}: {t.Message}{(t.FixLabel is null ? "" : " [" + t.FixLabel + "]")}"); break;
                    case "pick-ai": // pick-ai Codex: chooses that AI in the open project
                        if (Ws()?.DataContext is Workspace.WorkspaceViewModel wvm && wvm.Providers.FirstOrDefault(p => p.Name == arg) is { } prov)
                        { wvm.SelectedProvider = prov; await Task.Delay(1500); log.Add("usage: " + wvm.UsageSource + " · " + wvm.UsageText); }
                        else log.Add("not there");
                        break;
                    case "terminal-side": await Task.Delay(300); log.Add(Ws()?.DevPaneTerminal(arg) ?? "no window"); await Task.Delay(1500); log.Add(Ws()?.DevPaneTerminal("") ?? ""); break;
                    case "history": log.Add(Ws()?.DevNav(arg) ?? "no window"); await Task.Delay(500); break;
                    case "terminal-tab": log.Add(Ws()?.DevTerminalTab() ?? "no window"); await Task.Delay(1200); break;
                    case "terminal-text": foreach (var l in (Ws()?.DevTerminalText(arg) ?? "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(25)) log.Add("  " + l); break;
                    case "complete": foreach (var l in await (Ws()?.DevComplete(arg) ?? Task.FromResult(new List<string> { "no window" }))) log.Add(l); break;
                    case "diagnostics": foreach (var l in Ws()?.DevDiagnostics() ?? []) log.Add("  " + l); break;
                    case "code": log.Add(Ws() is { } wsCode ? await wsCode.DevCode(arg) : "no window"); await Task.Delay(1500); break; // code definicion|referencias|formatear|comentar|problemas|plegar|cursor L:C|rename X|escribir T
                    case "tests-list": foreach (var l in Ws()?.DevTests() ?? []) log.Add("  " + l); break;
                    case "tests": Ws()?.DevRunTests(); break;
                    case "tests-summary": log.Add(Ws()?.DevSummary(arg) ?? "no window"); break;
                    case "git": log.Add(Ws()?.DevGit() ?? "no window"); break;
                    case "git-commit": Ws()?.DevCommitPopup(); await Task.Delay(800); break;
                    case "git-blame": if (Ws() is { } wsBlame) await wsBlame.DevBlame(); await Task.Delay(500); break;
                    case "git-graph": Ws()?.DevGitGraph(); await Task.Delay(2500); break;
                    case "git-action": Ws()?.DevGitAction(arg); await Task.Delay(3000); break;
                    case "git-search": if (Ws() is { } wsGb) await wsGb.DevGitSearch(arg); break;
                    case "capture-dialog": log.Add(ScreenGrab(arg)); break; // what's really on screen (corners, shadow, ClearType)
                    case "new-project": // new-project <name> | <folder>: creates it with the real window and says whether it opened
                    {
                        var np = arg.Split(" | ");
                        var win = new Views.NewProjectWindow(((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).Settings) { Owner = Application.Current.MainWindow };
                        win.Loaded += (_, _) => win.DevCreate(np[0], np[1], np.Length > 2 ? np[2] : "empty");
                        var ok = win.ShowDialog();
                        log.Add($"result={ok} folder={win.CreatedFolder}");
                        break;
                    }
                    case "open-chat": (Application.Current.MainWindow as MainWindow)?.OpenChat(); await Task.Delay(2500); goto case "chat-place";
                    case "chat-place":
                    {
                        var mw = Application.Current.MainWindow!;
                        var cw = Application.Current.Windows.OfType<Workspace.WorkspaceWindow>().FirstOrDefault(x => x.Embedded);
                        log.Add($"main {mw.Left:0},{mw.Top:0} {mw.ActualWidth:0}x{mw.ActualHeight:0} state={mw.WindowState} · chat " +
                                (cw is null ? "no" : $"{cw.Left:0},{cw.Top:0} {cw.ActualWidth:0}x{cw.ActualHeight:0} visible={cw.IsVisible} style={cw.WindowStyle}"));
                        break;
                    }
                    case "go-home": ((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).ShowHomeCommand.Execute(null); await Task.Delay(800); break;
                    case "go-explanations": ((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).ShowExplanationsCommand.Execute(null); await Task.Delay(800); break;
                    case "border-test": // paints a card with the hover border, to look at its corners
                    {
                        // Variants: border thickness and opacity (one per row)
                        var stack = new System.Windows.Controls.StackPanel();
                        foreach (var hover in new[] { false, true })
                        {
                            var card = new Controls.SmoothBorder { Width = 300, Height = 80, CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 10) };
                            card.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, hover ? "Panel2" : "Panel");
                            card.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, hover ? "AccentHoverLine" : "Line");
                            if (hover) card.StrokeWidth = 1.6;
                            stack.Children.Add(card);
                        }
                        var host = new System.Windows.Controls.Border { Padding = new Thickness(10), Child = stack };
                        host.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "Bg");
                        host.Measure(new Size(320, 470)); host.Arrange(new Rect(0, 0, 320, 470)); host.UpdateLayout();
                        var bmp = new RenderTargetBitmap(320, 470, 96, 96, PixelFormats.Pbgra32);
                        bmp.Render(host);
                        var pngFile = AppPaths.In("dev", "borde-prueba.png");
                        using (var fs = File.Create(pngFile)) { var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp)); enc.Save(fs); }
                        log.Add(pngFile);
                        break;
                    }
                    case "show-new-project": // the create project window, non-modal (to capture it); «close-new-project» closes it
                    {
                        var npw = new Views.NewProjectWindow(((ViewModels.MainViewModel)Application.Current.MainWindow!.DataContext).Settings);
                        npw.Show();
                        await Task.Delay(1500);
                        break;
                    }
                    case "template": // Rust template: chooses it in the open create project window
                        foreach (var w in Application.Current.Windows.OfType<Views.NewProjectWindow>()) w.DevPick(arg);
                        await Task.Delay(600);
                        break;
                    case "close-new-project": foreach (var w in Application.Current.Windows.OfType<Views.NewProjectWindow>().ToList()) w.Close(); break;
                    case "close-dialogs": foreach (var d in Application.Current.Windows.OfType<Views.BooDialog>().ToList()) d.Close(); await Task.Delay(300); break;
                    case "dialog": // dialog update|delete|save|error|info|shortcuts|connect: opens it without waiting (to capture it)
                        _ = Application.Current.Dispatcher.BeginInvoke(new Action(() => DevDialog(arg)));
                        await Task.Delay(1200);
                        break;
                    case "crash-test": // an unexpected error on the UI thread (to test the reports)
                        Application.Current.Dispatcher.BeginInvoke(new Action(() => throw new InvalidOperationException(@"Test failure in C:\Users\" + Environment.UserName + @"\Documents\Secret\Order.cs for tudor@example.com")));
                        await Task.Delay(800);
                        break;
                    case "git-op": log.Add(Ws() is { } wsGo ? await wsGo.DevGitOp(arg) : "no window"); break;
                    case "git-select": Ws()?.DevGitSelect(int.Parse(arg)); await Task.Delay(1200); break;
                    case "git-switch": log.Add(Ws() is { } wsGc ? await wsGc.DevGitSwitch(arg) : "no window"); break;
                    case "git-lanes": foreach (var l in Ws()?.DevGitLayout() ?? []) log.Add(l); break;
                    case "debug": log.Add(Ws() is { } wsDbg ? await wsDbg.DevDebug(arg) : "no window"); break; // debug breakpoint file:line | start [name] | continue | step | step-in | stop
                    case "colors": foreach (var l in Ws()?.DevColors(arg) ?? []) log.Add(l); break;
                    case "split-close": Ws()?.DevSplitClose(); break;
                    case "run-status": log.Add(Ws()?.DevRunState() ?? "no window"); break;
                    case "pin": Ws()?.DevPin(); await Task.Delay(400); break;
                    case "lsp-info":
                    {
                        Workspace.Lsp.LanguageServers.ForgetMissing();
                        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
                        log.Add("npm -g: " + npm + " exists=" + Directory.Exists(npm));
                        if (Directory.Exists(npm)) log.Add("  " + string.Join(", ", Directory.GetFiles(npm, "*.cmd").Select(Path.GetFileName)));
                        var nm = Path.Combine(npm, "node_modules");
                        if (Directory.Exists(nm)) log.Add("  modules: " + string.Join(", ", Directory.GetDirectories(nm).Select(Path.GetFileName)) + " · @angular: " + (Directory.Exists(Path.Combine(nm, "@angular")) ? string.Join(",", Directory.GetDirectories(Path.Combine(nm, "@angular")).Select(Path.GetFileName)) : "-"));
                        foreach (var srv in Workspace.Lsp.LanguageServers.All.Where(x => x.Name is "TypeScript" or "Angular"))
                            log.Add($"  {srv.Name}: {Workspace.Lsp.LanguageServers.Locate(srv) ?? "NO"}");
                        log.Add("  node: " + (Ai.ProcessRunner.FindOnPath("node") ?? "NO"));
                        break;
                    }
                    case "git-cmd": log.Add(Ws() is { } wsCmd ? await wsCmd.DevGitCmd(arg) : "no window"); await Task.Delay(800); break;
                    case "git-console": log.Add(Ws()?.DevGitConsole(arg) ?? "no window"); await Task.Delay(1200); break;
                    case "git-close": Ws()?.DevCloseGraph(); await Task.Delay(500); break;
                    case "notices": foreach (var t in Troubles.Active.ToList()) log.Add($"  [{t.Id}] {t.Message} · {t.Detail}"); break;
                    case "notices-clear": foreach (var t in Troubles.Active.ToList()) Troubles.Resolve(t.Id); break;
                    case "close-settings":
                        foreach (var sw in Application.Current.Windows.OfType<Views.SettingsWindow>().ToList()) sw.Close();
                        break;
                    case "capture": log.AddRange(await CaptureAsync(arg.Length > 0 ? arg : "capture")); break;
                    case "installer": log.AddRange(await Installer(arg)); break; // builds the installer and captures its steps (arg: en)
                    case "build":
                        Compile(log);
                        Write(log);
                        return; // BooSight closes to rebuild
                    default: log.Add($"I don't know how to do «{cmd}»"); continue;
                }
                log.Add("ok " + line);
            }
            catch (Exception ex) { log.Add($"ERROR {line}: {ex.Message}"); }
        }
        Write(log);
    }

    /// <summary>Width × height of an image and what it would cost in tokens (width × height / 750).</summary>
    private static string ImageSize(byte[] img)
    {
        try
        {
            using var ms = new MemoryStream(img);
            var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            return $"{frame.PixelWidth}×{frame.PixelHeight} (≈{frame.PixelWidth * frame.PixelHeight / 750} tokens)";
        }
        catch (Exception) { return ""; }
    }

    private static Boo.Workspace.WorkspaceWindow? Ws() =>
        Application.Current.Windows.OfType<Boo.Workspace.WorkspaceWindow>().FirstOrDefault(w => w.IsActive)
        ?? Application.Current.Windows.OfType<Boo.Workspace.WorkspaceWindow>().LastOrDefault();

    /// <summary>
    /// Every visible BooSight window (also the palette and floating panels), rendered by WPF to a PNG.
    /// What isn't WPF (built-in browser, terminal) comes out black. Never what's behind BooSight.
    /// </summary>
    private static async Task<List<string>> CaptureAsync(string name)
    {
        var dir = Path.Combine(_dir, "dev");
        Directory.CreateDirectory(dir);
        var saved = new List<string>();
        int n = 0;
        foreach (var source in PresentationSource.CurrentSources.OfType<HwndSource>().ToList())
        {
            if (source.RootVisual is not FrameworkElement root || !root.IsVisible || root.ActualWidth < 20 || root.ActualHeight < 20) continue;
            if (root is Window { WindowState: WindowState.Minimized }) continue;
            var dpi = VisualTreeHelper.GetDpi(root);
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(root);
            // RenderTargetBitmap doesn't see what WebView2 paints (browser, diagram): each one is asked for its image and it's painted on top.
            var overlay = new DrawingVisual();
            bool any = false;
            using (var dc = overlay.RenderOpen())
            {
                foreach (var wv in Descendants(root).OfType<Microsoft.Web.WebView2.Wpf.WebView2>())
                {
                    if (!wv.IsVisible || wv.CoreWebView2 is null || wv.ActualWidth < 4 || wv.ActualHeight < 4) continue;
                    try
                    {
                        using var ms = new MemoryStream();
                        await wv.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
                        ms.Position = 0;
                        var img = new BitmapImage();
                        img.BeginInit(); img.CacheOption = BitmapCacheOption.OnLoad; img.StreamSource = ms; img.EndInit();
                        var at = wv.TransformToAncestor(root).Transform(new Point(0, 0));
                        dc.DrawImage(img, new Rect(at.X, at.Y, wv.ActualWidth, wv.ActualHeight));
                        any = true;
                    }
                    catch { }
                }
            }
            if (any) bmp.Render(overlay);
            var kind = root is Window w ? Safe(w.Title) : "floating";
            var file = Path.Combine(dir, $"{name}-{++n}-{kind}.png");
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(file)) enc.Save(fs);
            saved.Add("capture " + Path.GetFileName(file));
        }
        return saved;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject d)
    {
        int c = VisualTreeHelper.GetChildrenCount(d);
        for (int i = 0; i < c; i++)
        {
            var ch = VisualTreeHelper.GetChild(d, i);
            yield return ch;
            foreach (var x in Descendants(ch)) yield return x;
        }
    }

    private static string Safe(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(s.Select(c => bad.Contains(c) || c == ' ' ? '_' : c).ToArray());
        return clean.Length > 40 ? clean[..40] : clean;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>Screen copy around the last open dialog (with a margin to see the shadow).</summary>
    private static string ScreenGrab(string name)
    {
        Window? w = name.StartsWith("home") ? Application.Current.MainWindow : Application.Current.Windows.OfType<Views.BooDialog>().LastOrDefault();
        w ??= Application.Current.Windows.OfType<Workspace.WorkspaceWindow>().FirstOrDefault();
        if (w is null) return "no dialog";
        GetWindowRect(new WindowInteropHelper(w).Handle, out var r);
        int pad = 30, x = r.Left - pad, y = r.Top - pad, wd = r.Right - r.Left + pad * 2, ht = r.Bottom - r.Top + pad * 2;
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, wd, ht);
        var old = SelectObject(mem, bmp);
        BitBlt(mem, 0, 0, wd, ht, screen, x, y, 0x00CC0020 | 0x40000000); // SRCCOPY | CAPTUREBLT
        SelectObject(mem, old);
        var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        DeleteObject(bmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        var file = AppPaths.In("dev", name + ".png");
        using (var fs = File.Create(file)) { var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(src)); enc.Save(fs); }
        return file;
    }

    private static void DevDialog(string which)
    {
        switch (which)
        {
            case "update": _ = Updater.DevOfferAsync("1.6.0"); break;
            case "delete": Views.BooDialog.Confirm(null, Loc.T("Delete this conversation?"), Loc.F("“{0}” is removed from the history and can't be recovered.", "Fix the login"), Loc.T("Delete"), danger: true); break;
            case "save":
                Views.BooDialog.AskSave(null, Loc.T("Save before closing?"), Loc.T("These files have unsaved changes. If you don't save them, they're lost."),
                    Views.BooDialog.Well(Views.BooDialog.Bullets(["Program.cs", "appsettings.json", "Order.cs"], mark: "●", markBrush: "AccentText")));
                break;
            case "error": Views.BooDialog.Error(null, Loc.T("BooSight couldn't start"), Loc.T("Open it again. If it happens again, the details are in boosight.log (and a crash report has been saved)."), "System.InvalidOperationException: test\n   at Boo.App.OnStartup()"); break;
            case "info": Views.BooDialog.Info(null, Loc.T("BooSight is already open"), Loc.T("Look for it in the taskbar. Only one can be open at a time: the AIs talk to it through a single port.")); break;
            case "feedback": Views.FeedbackDialog.Open(null); break;
            case "idea": Views.FeedbackDialog.Open(null, "idea"); break;
            case "shortcuts": Application.Current.Windows.OfType<Workspace.WorkspaceWindow>().FirstOrDefault()?.DevShortcuts(); break;
            case "connect":
                Views.BooDialog.Info(null, Loc.T("Project connected"),
                    Loc.T("Open your AI (Claude Code, Codex…) in that folder and start working: it will read CLAUDE.md or AGENTS.md and explain its decisions here."),
                    Views.BooDialog.Stack(Views.BooDialog.Well(Views.BooDialog.Bullets(["CLAUDE.md", "AGENTS.md", ".mcp.json"], Loc.T("Done"), "✓", "Ok")),
                        Views.BooDialog.Note(Loc.T("For Codex or Cursor, see “Connect the AI” in Setup."))), Views.DialogTone.Success, Loc.T("Great"));
                break;
        }
    }

    /// <summary>The build script in «auto» mode: closes BooSight, builds and reopens it (if it fails, opens the previous one).</summary>
    private static void Compile(List<string> log)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "compilar-boosight.bat"))) dir = dir.Parent;
        if (dir is null) { log.Add("can't find compilar-boosight.bat"); return; }
        CrashReports.EndSession(); // the script force-closes it: it isn't an unexpected close
        Process.Start(new ProcessStartInfo(Path.Combine(dir.FullName, "compilar-boosight.bat"), "auto")
        {
            UseShellExecute = true, WorkingDirectory = dir.FullName, WindowStyle = ProcessWindowStyle.Minimized,
        });
        log.Add("building");
    }

    /// <summary>
    /// Builds the installer (without BooSight inside) in obj\setupdev and opens it off-screen with --captura:
    /// it leaves an image of each step in dev\setup-*.png and closes by itself.
    /// </summary>
    private static async Task<List<string>> Installer(string arg)
    {
        var log = new List<string>();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "compilar-boosight.bat"))) dir = dir.Parent;
        if (dir is null) { log.Add("repository not found"); return log; }
        var outDir = Path.Combine(dir.FullName, "obj", "setupdev");
        var proj = Path.Combine(dir.FullName, "Installer", "BooSetup", "BooSetup.csproj");
        var (code, output) = await RunHidden("dotnet", $"build \"{proj}\" -c Debug -nologo -v q -p:BooDev=true -o \"{outDir}\"", dir.FullName, 300_000);
        if (code != 0)
        {
            log.Add("ERROR building the installer:");
            log.AddRange(output.Split('\n').Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Take(20));
            return log;
        }
        log.Add("installer built");
        var dev = Path.Combine(_dir, "dev");
        foreach (var old in Directory.EnumerateFiles(dev, "setup-*.png")) try { File.Delete(old); } catch { }
        var lang = arg.Trim() == "en" ? "--en" : "--es";
        var (c2, o2) = await RunHidden(Path.Combine(outDir, "BooSight-Setup.exe"), $"--captura \"{dev}\" {lang}", outDir, 90_000);
        log.Add($"capture: code {c2} {o2.Trim()}");
        log.AddRange(Directory.EnumerateFiles(dev, "setup-*.png").Select(Path.GetFileName)!);
        return log;
    }

    private static readonly List<Process> Launched = [];

    private static async Task<(int Code, string Output)> RunHidden(string exe, string args, string wd, int timeoutMs)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = wd,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, await o + await e);
    }

    private static void Write(List<string> log)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(_dir, "dev"));
            File.WriteAllLines(Path.Combine(_dir, "dev", "result.txt"), log);
        }
        catch { }
    }
}
#endif
