using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Services;
using Boo.Workspace.Debug;
using ICSharpCode.AvalonEdit;

namespace Boo.Workspace;

/// <summary>
/// The debugger: breakpoints (click in the margin or F9), debug the project (C# with netcoredbg, Python with
/// debugpy), and when stopped: the marked line, variables (expandable), the call stack and the buttons
/// Continue (F5), Step (F10), Step into (F11), Step out (Shift+F11) and Stop (Shift+F5). What the program writes shows in
/// the terminal's «Debug» tab; if it's a website, it opens in BooSight's browser.
/// </summary>
public partial class WorkspaceWindow : IBreakpointHost
{
    private readonly Dictionary<string, SortedSet<int>> _breakpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<BreakpointMargin> _bpMargins = [];
    private DapClient? _dap;
    private int? _dapThread;
    private (string Path, int Line)? _debugAt;
    private TerminalSession? _debugLog;
    private Controls.AgentLogView? _debugLogView;
    private Border? _debugPanel;
    private TextBlock? _debugState;
    private TreeView? _debugVars;
    private ListBox? _debugStack;
    private bool _debugBrowserOpened;
    private RunTarget? _debugTarget;

    private System.Threading.CancellationTokenSource? _session;
    private bool IsDebugging => _session != null;
    private int _pauseVersion, _frameVersion;
    private bool _ready, _stepping;
    private void DebugClosed(object? sender, EventArgs e) => _ = StopDebugAsync();

    // ───────────── Breakpoints ─────────────

    public bool HasBreakpoint(string path, int line) => _breakpoints.TryGetValue(path, out var set) && set.Contains(line);

    public int? StoppedLine(string path) => _debugAt is { } at && string.Equals(at.Path, path, StringComparison.OrdinalIgnoreCase) ? at.Line : null;

    public void ToggleBreakpoint(string path, int line)
    {
        if (!_breakpoints.TryGetValue(path, out var set)) _breakpoints[path] = set = [];
        if (!set.Remove(line)) set.Add(line);
        else _bpConditions.Remove((path, line));
        BreakpointsChanged(path);
    }

    private void BreakpointsChanged(string path)
    {
        foreach (var m in _bpMargins) m.Refresh();
        SaveBreakpoints();
        if (_dap is not null) _ = SendBreakpointsAsync(path);
    }

    // ── Conditions (right click in the margin) ──

    private readonly Dictionary<(string Path, int Line), string> _bpConditions = new();

    public bool HasCondition(string path, int line) => _bpConditions.ContainsKey((path, line));

    public void EditCondition(string path, int line, FrameworkElement anchor, double y)
    {
        _bpConditions.TryGetValue((path, line), out var current);
        var box = new TextBox { Text = current ?? "", MinWidth = 300, Padding = new Thickness(8, 4, 8, 4), FontSize = 13 };
        System.Windows.Automation.AutomationProperties.SetName(box, Loc.T("Breakpoint condition"));
        box.SetResourceReference(Control.FontFamilyProperty, "Mono");
        var label = new TextBlock
        {
            Text = Loc.F("Stop at line {0} only if… (e.g. “total > 10”). Enter to save; empty: always.", line),
            FontSize = 11.5, Margin = new Thickness(2, 6, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 320,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        var border = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(8), BorderThickness = new Thickness(1), Child = new StackPanel { Children = { box, label } } };
        border.SetResourceReference(Border.BackgroundProperty, "Panel");
        border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        var popup = new System.Windows.Controls.Primitives.Popup
        {
            Child = border, StaysOpen = false, AllowsTransparency = true, PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Relative, HorizontalOffset = 18, VerticalOffset = y - 10,
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { popup.IsOpen = false; e.Handled = true; }
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            popup.IsOpen = false;
            var cond = box.Text.Trim();
            if (!_breakpoints.TryGetValue(path, out var set)) _breakpoints[path] = set = [];
            set.Add(line);
            if (cond.Length == 0) _bpConditions.Remove((path, line)); else _bpConditions[(path, line)] = cond;
            BreakpointsChanged(path);
        };
        popup.IsOpen = true;
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }

    // ── Saved with the project ──

    private bool _bpLoaded;

    private void LoadBreakpoints()
    {
        _bpLoaded = true;
        if (!_vm.Settings.Current.Breakpoints.TryGetValue(_vm.Root, out var list)) return;
        foreach (var entry in list)
        {
            var parts = entry.Split('|', 3);
            if (parts.Length < 2 || !int.TryParse(parts[1], out var line) || !File.Exists(parts[0])) continue;
            if (!_breakpoints.TryGetValue(parts[0], out var set)) _breakpoints[parts[0]] = set = [];
            set.Add(line);
            if (parts.Length == 3 && parts[2].Length > 0) _bpConditions[(parts[0], line)] = parts[2];
        }
    }

    private void SaveBreakpoints()
    {
        var root = _vm.Root;
        var list = _breakpoints.SelectMany(kv => kv.Value.Select(l => kv.Key + "|" + l + (_bpConditions.TryGetValue((kv.Key, l), out var c) ? "|" + c : ""))).ToList();
        SaveSettings(s =>
        {
            var all = new Dictionary<string, List<string>>(s.Breakpoints, StringComparer.OrdinalIgnoreCase);
            if (list.Count == 0) all.Remove(root); else all[root] = list;
            s.Breakpoints = all;
        });
    }

    // ── They follow their line when typing above it or deleting lines ──

    private readonly HashSet<ICSharpCode.AvalonEdit.Document.TextDocument> _bpTracked = [];

    private void TrackBreakpoints(ICSharpCode.AvalonEdit.Document.TextDocument? doc)
    {
        if (doc is null || !_bpTracked.Add(doc)) return;
        doc.Changed += (_, e) =>
        {
            var path = _vm.Documents.FirstOrDefault(d => d.Document == doc)?.FullPath;
            if (path is null || !_breakpoints.TryGetValue(path, out var set) || set.Count == 0) return;
            int added = e.InsertedText.Text.Count(c => c == '\n'), removed = e.RemovedText.Text.Count(c => c == '\n');
            if (added == removed) return;
            var startLine = doc.GetLineByOffset(Math.Min(e.Offset, doc.TextLength));
            int line = startLine.LineNumber;
            bool atStart = e.Offset == startLine.Offset;
            var moved = new SortedSet<int>();
            var conds = new Dictionary<int, string>();
            foreach (var bp in set)
            {
                _bpConditions.Remove((path, bp), out var cond);
                int nl;
                if (bp < line || bp == line && !atStart) nl = bp;
                else if (removed > 0 && bp > line && bp <= line + removed) continue; // its line was deleted
                else nl = Math.Max(1, bp + added - removed);
                moved.Add(nl);
                if (cond is not null) conds[nl] = cond;
            }
            _breakpoints[path] = moved;
            foreach (var (l, c) in conds) _bpConditions[(path, l)] = c;
            BreakpointsChanged(path);
        };
    }

    private void AttachDebug(TextEditor editor, Func<string?> path)
    {
        if (!_bpLoaded) LoadBreakpoints();
        var margin = new BreakpointMargin(path, this);
        editor.TextArea.LeftMargins.Insert(0, margin);
        _bpMargins.Add(margin);
        TrackBreakpoints(editor.Document);
        editor.DocumentChanged += (_, _) => TrackBreakpoints(editor.Document);
    }

    private void RefreshDebugMarks() { foreach (var m in _bpMargins) m.Refresh(); }

    private void ToggleBreakpointAtCaret()
    {
        var (ed, _, path) = CodeTarget();
        if (path is null || ed.Document is null) return;
        ToggleBreakpoint(path, ed.TextArea.Caret.Line);
    }

    // ───────────── What can be debugged ─────────────

    private static string? ProjectOf(RunTarget t) => t.ProjectFile;

    private static bool Debuggable(RunTarget t) =>
        (t.Language is "C#" or "F#" or "Visual Basic" && ProjectOf(t) is not null && t.Framework is not "MAUI")
        || (t.Language == "Python" && t.Command is not null)
        || (t.Language == "Go" && t.Command?.StartsWith("go run") == true);

    private RunTarget? DefaultDebugTarget() =>
        _runTargets.Where(Debuggable).OrderByDescending(t => t.Id == _runLast).FirstOrDefault();

    // ───────────── Start ─────────────

    private async Task StartDebugAsync(RunTarget? target = null)
    {
        if (IsDebugging) return;
        target ??= DefaultDebugTarget();
        if (target is null)
        {
            Hint(Editor, Loc.T("There's nothing to debug here (for now: C#, Python and Go projects)."));
            return;
        }
        if (!_vm.TrySaveAll()) { Hint(Editor, Loc.T("Debugging cancelled. There are unsaved files.")); return; }
        _debugTarget = target;
        _debugBrowserOpened = false;
        // The session stays active after the launch completes.
        var session = _session = new System.Threading.CancellationTokenSource();
        var token = session.Token;
        Closed += DebugClosed;
        try
        {
            OpenDebugLog(target);
            ShowDebugPanel();
            SetDebugState(Loc.T("Preparing to debug…"));
            if (target.Language == "Python") await StartPythonAsync(target, token);
            else if (target.Language == "Go") await StartGoAsync(target, token);
            else await StartDotnetAsync(target, token);
        }
        catch (Exception ex)
        {
            if (_session != session) return;
            DebugNote(Loc.F("Couldn't start debugging: {0}", ex.Message), error: true);
            await StopDebugAsync();
        }
    }

    private void OpenDebugLog(RunTarget target)
    {
        if (_debugLog is null || !_terminals.Contains(_debugLog))
        {
            _debugLogView = new Controls.AgentLogView { Visibility = Visibility.Collapsed };
            _debugLog = new TerminalSession(Loc.T("Debug"), Loc.T("Program output while debugging"), _debugLogView, isReadOnly: true);
            _terminals.Add(_debugLog);
            TerminalHost.Children.Add(_debugLogView);
            TerminalTabs.ItemsSource ??= _terminals;
        }
        _debugLogView!.AddTurnHeader(Loc.F("{0} · debugging {1}", DateTime.Now.ToString("HH:mm"), target.Name));
        Activate(_debugLog);
        ShowPanel();
    }

    private void DebugNote(string text, bool error = false)
    {
        if (_debugLogView is null) return;
        if (error) _debugLogView.AddOutput(text, true); else _debugLogView.AddNote(text);
    }

    private void DebugOutput(string text)
    {
        if (_debugLogView is null || text.Length == 0) return;
        _debugLogView.AddOutput(text.TrimEnd('\n'), false);
        // A website: when it says where it listens, it opens in BooSight's browser (once).
        if (!_debugBrowserOpened && Regex.Match(text, @"https?://(localhost|127\.0\.0\.1|\[::\]|0\.0\.0\.0)(:\d+)?[^\s""']*") is { Success: true } m)
        {
            _debugBrowserOpened = true;
            var url = m.Value.Replace("[::]", "localhost").Replace("0.0.0.0", "localhost");
            OpenBrowser();
            BrowserPanel.Navigate(url);
        }
    }

    // ── .NET (netcoredbg) ──

    private static string? NetcoredbgPath()
    {
        var mine = Path.Combine(AppPaths.DataDir, "tools", "netcoredbg", "netcoredbg.exe");
        return File.Exists(mine) ? mine : Ai.ProcessRunner.FindOnPath("netcoredbg");
    }

    private async Task StartDotnetAsync(RunTarget target, System.Threading.CancellationToken token)
    {
        if (NetcoredbgPath() is not { } dbg)
        {
            OfferInstall("netcoredbg", Loc.T("Debugging C# needs the netcoredbg debugger (free, by Samsung, used by other editors too)."),
                "$d = Join-Path $env:LOCALAPPDATA 'BooSight\\tools'; New-Item -ItemType Directory -Force $d | Out-Null; " +
                "$z = Join-Path $d 'netcoredbg.zip'; " +
                "Invoke-WebRequest 'https://github.com/Samsung/netcoredbg/releases/latest/download/netcoredbg-win64.zip' -OutFile $z; " +
                "Expand-Archive -Force $z $d; Remove-Item $z; Write-Host 'netcoredbg instalado en' (Join-Path $d 'netcoredbg')");
            await StopDebugAsync();
            return;
        }
        var proj = ProjectOf(target)!;
        DebugNote(Loc.F("Building {0}…", Path.GetFileName(proj)));
        var (ok, dll) = await BuildForDebug(proj, target.TargetFramework, token);
        token.ThrowIfCancellationRequested();
        if (!ok || dll is null) { DebugNote(Loc.T("Build failed: see the errors above."), error: true); await StopDebugAsync(); return; }

        var projDir = Path.GetDirectoryName(proj)!;
        _dap = DapClient.Start(dbg, ["--interpreter=vscode"], projDir);
        await LaunchAsync("coreclr", new JsonObject
        {
            ["name"] = target.Name, ["type"] = "coreclr", ["request"] = "launch",
            ["program"] = dll, ["cwd"] = projDir, ["args"] = new JsonArray(), ["stopAtEntry"] = false, ["console"] = "internalConsole",
            ["justMyCode"] = true,
            ["env"] = new JsonObject { ["ASPNETCORE_ENVIRONMENT"] = "Development", ["DOTNET_ENVIRONMENT"] = "Development" },
        });
    }

    private async Task<(bool Ok, string? Dll)> BuildForDebug(string proj, string? framework, System.Threading.CancellationToken token)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(proj)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "build", proj, "-c", "Debug", "-nologo", "-v", "q", "-clp:NoSummary", "-t:Build", "-getProperty:TargetPath" }) psi.ArgumentList.Add(a);
        if (framework != null) { psi.ArgumentList.Add("-f"); psi.ArgumentList.Add(framework); }
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        psi.Environment["PATH"] = Ai.ProcessRunner.FreshPath();
        using var p = Process.Start(psi)!;
        using var stop = token.Register(() => { try { p.Kill(entireProcessTree: true); } catch { } });
        var stdout = p.StandardOutput.ReadToEndAsync(token);
        var stderr = p.StandardError.ReadToEndAsync(token);
        await p.WaitForExitAsync(token);
        var output = await stdout;
        var errors = await stderr;
        token.ThrowIfCancellationRequested();
        var items = (output + "\n" + errors).Split('\n')
            .Select(line => ProjectCheck.Parse(line, psi.WorkingDirectory))
            .OfType<(string File, Lsp.LspDiagnostic Item)>().Distinct().ToList();
        _vm.Lsp.SetBuildResults(proj, items);
        var dll = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => Path.IsPathFullyQualified(l) && File.Exists(l));
        if (p.ExitCode == 0 && dll != null) return (true, dll);
        DebugNote(string.Join("\n", (errors + "\n" + output).Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(20)), true);
        return (false, null);
    }

    // ── Go (delve) ──

    private static string? DelvePath()
    {
        if (Ai.ProcessRunner.FindOnPath("dlv") is { } dlv) return dlv;
        var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "go", "bin", "dlv.exe");
        return File.Exists(home) ? home : null;
    }

    private async Task StartGoAsync(RunTarget target, System.Threading.CancellationToken token)
    {
        if (DelvePath() is not { } dlv)
        {
            OfferInstall("delve", Loc.T("Debugging Go needs Delve (the Go debugger)."), "go install github.com/go-delve/delve/cmd/dlv@latest");
            await StopDebugAsync();
            return;
        }
        // «go run .» → the folder; «go run ./cmd/api» → that subfolder.
        var pkg = target.Command!["go run".Length..].Trim();
        var program = Path.GetFullPath(Path.Combine(target.Folder, pkg.Length == 0 ? "." : pkg));
        DebugNote(Loc.F("Building {0} with Delve…", target.Name));
        var connected = await DapClient.StartTcpAsync(dlv, port => ["dap", "--listen", $"127.0.0.1:{port}"], target.Folder);
        if (token.IsCancellationRequested) { await connected.DisposeAsync(); return; }
        _dap = connected;
        await LaunchAsync("go", new JsonObject
        {
            ["name"] = target.Name, ["type"] = "go", ["request"] = "launch", ["mode"] = "debug",
            ["program"] = program, ["cwd"] = target.Folder,
        });
    }

    // ── Python (debugpy) ──

    private async Task StartPythonAsync(RunTarget target, System.Threading.CancellationToken token)
    {
        var cmd = target.Command!;
        if (cmd.Contains("-m venv")) { DebugNote(Loc.T("Run it once first (▶) so the virtual environment is created; then you can debug."), error: true); await StopDebugAsync(); return; }
        var venv = Regex.Match(cmd, @"'([^']*python\.exe)'") is { Success: true } v ? v.Groups[1].Value : null;
        var python = venv is not null ? Path.GetFullPath(Path.Combine(target.Folder, venv)) : "python";
        var rest = Regex.Replace(cmd, @"^(&\s*'[^']*'|python|uv run python|poetry run python)\s*", "").Trim();

        var installed = await Task.Run(() => PythonHas(python, "debugpy", target.Folder));
        token.ThrowIfCancellationRequested();
        if (!installed)
        {
            OfferInstall("debugpy", Loc.T("Debugging Python needs debugpy (Microsoft's Python debugger)."),
                $"& '{python.Replace("'", "''")}' -m pip install debugpy");
            await StopDebugAsync();
            return;
        }

        // «-m uvicorn app.main:app --reload»: the module with its arguments. No auto reload (it can't be debugged with it).
        var launch = new JsonObject
        {
            ["name"] = target.Name, ["type"] = "python", ["request"] = "launch", ["cwd"] = target.Folder, ["console"] = "internalConsole",
            ["justMyCode"] = true, ["python"] = python, ["redirectOutput"] = true,
        };
        var parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(a => a is not "--reload" and not "--debug").ToList();
        if (parts.Count >= 2 && parts[0] == "-m")
        {
            launch["module"] = parts[1];
            var args = parts.Skip(2).ToList();
            if (parts[1] == "flask") args.Add("--no-reload");
            launch["args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        }
        else if (parts.Count >= 1)
        {
            launch["program"] = Path.Combine(target.Folder, parts[0]);
            var args = parts.Skip(1).ToList();
            if (parts[0] == "manage.py" && args.Contains("runserver")) args.Add("--noreload");
            launch["args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        }
        _dap = DapClient.Start(python, ["-m", "debugpy.adapter"], target.Folder);
        await LaunchAsync("debugpy", launch);
    }

    private static bool PythonHas(string python, string module, string cwd)
    {
        try
        {
            var psi = new ProcessStartInfo(python) { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"import {module}");
            psi.Environment["PATH"] = Ai.ProcessRunner.FreshPath();
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit(15000)) { try { p.Kill(entireProcessTree: true); } catch { } return false; }
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private void OfferInstall(string name, string why, string script) =>
        Troubles.Report(new Trouble("debug-" + name, why, Loc.T("Install"), async _ =>
        {
            await Ai.AgentInstaller.RunInTerminalAsync(Loc.F("Install {0}", name), script);
            return Loc.T("Done: press “Debug” again.");
        }));

    // ── Common: initialize → launch → (initialized) → breakpoints → configurationDone ──

    private async Task LaunchAsync(string adapterId, JsonObject launchArgs)
    {
        var dap = _dap!;
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dap.Event += (name, body) =>
        {
            if (name == "initialized") initialized.TrySetResult();
            Dispatcher.BeginInvoke(() => { if (_dap == dap) OnDebugEvent(name, body); });
        };
        dap.Exited += () => Dispatcher.BeginInvoke(async () => { if (_dap == dap) await StopDebugAsync(); });

        var token = _session!.Token;
        await dap.RequestAsync("initialize", new JsonObject
        {
            ["clientID"] = "boosight", ["clientName"] = "BooSight", ["adapterID"] = adapterId, ["locale"] = "es",
            ["linesStartAt1"] = true, ["columnsStartAt1"] = true, ["pathFormat"] = "path",
            ["supportsVariableType"] = true, ["supportsRunInTerminalRequest"] = false,
        }, 30000);
        token.ThrowIfCancellationRequested();
        var launch = dap.RequestAsync("launch", launchArgs, 120000);
        var timeout = Task.Delay(30000, token);
        var first = await Task.WhenAny(initialized.Task, launch, timeout);
        if (first == launch) await launch;
        if (await Task.WhenAny(initialized.Task, timeout) == timeout)
            throw new TimeoutException(Loc.T("The debugger didn't initialize."));
        foreach (var file in _breakpoints.Keys.ToList())
        {
            if (_dap != dap) return;
            await SendBreakpointsAsync(file);
        }
        if (_dap != dap) return;
        await dap.RequestAsync("configurationDone", new JsonObject(), 15000);
        await launch;
        if (_dap != dap) return;
        _ready = true;
        UpdateDebugButtons();
        if (_dapThread == null) SetDebugState(Loc.F("Debugging {0}…", _debugTarget?.Name));
    }

    private async Task SendBreakpointsAsync(string path)
    {
        if (_dap is null) return;
        var lines = _breakpoints.TryGetValue(path, out var set) ? set.ToList() : [];
        try
        {
            await _dap.RequestAsync("setBreakpoints", new JsonObject
            {
                ["source"] = new JsonObject { ["path"] = path, ["name"] = Path.GetFileName(path) },
                ["breakpoints"] = new JsonArray(lines.Select(l =>
                {
                    var bp = new JsonObject { ["line"] = l };
                    if (_bpConditions.TryGetValue((path, l), out var c)) bp["condition"] = c;
                    return (JsonNode?)bp;
                }).ToArray()),
                ["lines"] = new JsonArray(lines.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()),
            });
        }
        catch (Exception ex) { DebugNote(Loc.F("Couldn't set the breakpoint in {0}: {1}", Path.GetFileName(path), ex.Message), error: true); }
    }

    // ───────────── Events ─────────────

    private async void OnDebugEvent(string name, JsonObject? body)
    {
        switch (name)
        {
            case "output":
                var cat = body?["category"]?.ToString();
                if (cat is "telemetry") return;
                DebugOutput(body?["output"]?.ToString() ?? "");
                break;
            case "stderr":
                break; // what the adapter writes for itself
            case "stopped":
                _pauseVersion++;
                _stepping = false;
                SetDebugState(Loc.T("Paused"));
                _dapThread = body?["threadId"]?.GetValue<int>() ?? _dapThread;
                var reason = body?["reason"]?.ToString() switch
                {
                    "breakpoint" => Loc.T("breakpoint"), "step" => Loc.T("step"), "exception" => Loc.T("exception"),
                    "pause" => Loc.T("pause"), "entry" => Loc.T("entry"), var r => r ?? "",
                };
                if (body?["reason"]?.ToString() == "exception" && body["text"] is { } text) DebugNote(Loc.F("Exception: {0}", text), error: true);
                await ShowStoppedAsync(reason);
                break;
            case "continued":
                _pauseVersion++;
                _stepping = false;
                _dapThread = null;
                _debugAt = null;
                RefreshDebugMarks();
                SetDebugState(Loc.T("Running…"));
                ClearDebugView();
                break;
            case "terminated":
            case "exited":
                if (name == "exited" && body?["exitCode"] is { } code) DebugNote(Loc.F("The program exited (code {0}).", code));
                if (name == "terminated") await StopDebugAsync();
                break;
        }
    }

    private async Task ShowStoppedAsync(string reason)
    {
        var version = _pauseVersion;
        if (_dap is null) return;
        try
        {
            if (_dapThread is null)
            {
                var threads = await _dap.RequestAsync("threads");
                if (_pauseVersion != version || _dap == null) return;
                _dapThread = threads?["threads"]?[0]?["id"]?.GetValue<int>();
            }
            UpdateDebugButtons();
            if (_dapThread == null) return;
            var st = await _dap.RequestAsync("stackTrace", new JsonObject { ["threadId"] = _dapThread, ["startFrame"] = 0, ["levels"] = 50 });
            if (_pauseVersion != version) return;
            var frames = (st?["stackFrames"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            _debugStack!.Items.Clear();
            foreach (var f in frames)
            {
                var src = f["source"]?["path"]?.ToString();
                var item = new ListBoxItem
                {
                    Content = $"{f["name"]}  —  {(src is null ? "?" : Path.GetFileName(src))}:{f["line"]}",
                    Tag = f, Padding = new Thickness(6, 2, 6, 2), FontSize = 12,
                };
                if (src is null || !File.Exists(src)) item.Opacity = 0.55; // code that isn't yours (.NET's, libraries')
                _debugStack.Items.Add(item);
            }
            var mine = frames.FirstOrDefault(f => f["source"]?["path"]?.ToString() is { } p && File.Exists(p)) ?? frames.FirstOrDefault();
            if (mine is null) return;
            _debugStack.SelectedIndex = frames.IndexOf(mine);
            SetDebugState(Loc.F("Stopped ({0}) at {1}:{2}", reason, Path.GetFileName(mine["source"]?["path"]?.ToString() ?? "?"), mine["line"]));
            Activate();
        }
        catch (Exception ex) { if (version == _pauseVersion) DebugNote(ex.Message, error: true); }
    }

    private async Task ShowFrameAsync(JsonObject frame)
    {
        var version = _pauseVersion;
        var selection = ++_frameVersion;
        _debugAt = null;
        var path = frame["source"]?["path"]?.ToString();
        int line = frame["line"]?.GetValue<int>() ?? 1;
        if (path is not null && File.Exists(path))
        {
            _debugAt = (Path.GetFullPath(path), line);
            Navigate(path, new Lsp.LspRange(line - 1, 0, line - 1, 0));
        }
        RefreshDebugMarks();
        // Variables: one node per scope (Locals, Globals…), the first one expanded.
        _debugVars!.Items.Clear();
        var scopes = await _dap!.RequestAsync("scopes", new JsonObject { ["frameId"] = frame["id"]?.DeepClone() });
        if (version != _pauseVersion || selection != _frameVersion) return;
        bool first = true;
        foreach (var s in (scopes?["scopes"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var item = VarItem(s["name"]?.ToString() ?? "", null, null, s["variablesReference"]?.GetValue<int>() ?? 0);
            _debugVars.Items.Add(item);
            if (first) { item.IsExpanded = true; first = false; }
        }
    }

    private TreeViewItem VarItem(string name, string? value, string? type, int reference)
    {
        var header = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12.5 };
        header.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        var n = new System.Windows.Documents.Run(name);
        n.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text");
        if (value is null) n.FontWeight = FontWeights.SemiBold;
        header.Inlines.Add(n);
        if (value is not null)
        {
            header.Inlines.Add(new System.Windows.Documents.Run(" = "));
            var v = new System.Windows.Documents.Run(value.Length > 300 ? value[..300] + "…" : value);
            v.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "AccentText");
            header.Inlines.Add(v);
        }
        if (!string.IsNullOrEmpty(type))
        {
            var t = new System.Windows.Documents.Run("  " + type) { FontSize = 11 };
            t.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextFaint");
            header.Inlines.Add(t);
        }
        var item = new TreeViewItem { Header = header, ToolTip = value is null ? null : $"{name} = {value}" };
        item.SetResourceReference(Control.ForegroundProperty, "Text");
        if (reference > 0)
        {
            item.Items.Add(new TreeViewItem { Header = Loc.T("…") });
            bool loaded = false;
            item.Expanded += async (_, e) =>
            {
                if (e.OriginalSource != item || loaded || _dap is null) return;
                loaded = true;
                item.Items.Clear();
                try
                {
                    var selection = _frameVersion;
                    var vars = await _dap.RequestAsync("variables", new JsonObject { ["variablesReference"] = reference });
                    if (selection != _frameVersion) return;
                    foreach (var v in ((vars?["variables"] as JsonArray)?.OfType<JsonObject>() ?? []).Take(300))
                        item.Items.Add(VarItem(v["name"]?.ToString() ?? "", v["value"]?.ToString() ?? "", v["type"]?.ToString(),
                            v["variablesReference"]?.GetValue<int>() ?? 0));
                }
                catch (Exception ex) { item.Items.Add(new TreeViewItem { Header = ex.Message }); }
            };
        }
        return item;
    }

    // ───────────── Controls ─────────────

    private async Task StepAsync(string command)
    {
        if (!_ready || _stepping || _dap is null || _dapThread is null) return;
        var version = ++_pauseVersion;
        var previous = _debugAt;
        _stepping = true;
        UpdateDebugButtons();
        _debugAt = null;
        RefreshDebugMarks();
        try { await _dap.RequestAsync(command, new JsonObject { ["threadId"] = _dapThread }); }
        catch (Exception ex)
        {
            if (_pauseVersion != version) return;
            _stepping = false;
            _debugAt = previous;
            RefreshDebugMarks();
            UpdateDebugButtons();
            DebugNote(ex.Message, true);
            return;
        }
        if (_pauseVersion == version) OnDebugEvent("continued", null);
    }

    private Task ContinueAsync() => StepAsync("continue");

    private async Task PauseAsync()
    {
        if (!_ready || _dap is null || _dapThread != null) return;
        var version = _pauseVersion;
        try
        {
            var threads = await _dap.RequestAsync("threads");
            var id = (threads?["threads"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault()?["id"]?.GetValue<int>();
            if (id is not null && version == _pauseVersion && _dap != null) await _dap.RequestAsync("pause", new JsonObject { ["threadId"] = id });
        }
        catch (Exception ex) { DebugNote(ex.Message, error: true); }
    }

    private async Task StopDebugAsync()
    {
        Closed -= DebugClosed;
        var session = _session;
        _session = null;
        session?.Cancel();
        session?.Dispose();
        _pauseVersion++;
        _ready = _stepping = false;
        var dap = _dap;
        _dap = null;
        _dapThread = null;
        _debugAt = null;
        RefreshDebugMarks();
        ClearDebugView();
        SetDebugState(Loc.T("Debugging finished."));
        if (_debugPanel is not null) _debugPanel.Visibility = Visibility.Collapsed;
        if (dap is not null)
        {
            DebugNote(Loc.T("Debugging finished."));
            await dap.DisposeAsync();
        }
    }

    /// <summary>Keys while debugging (and F9 always in the code). True if the key was handled.</summary>
    private bool HandleDebugKeys(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key == Key.F9 && mods == ModifierKeys.None && InCodeEditor()) { ToggleBreakpointAtCaret(); return true; }
        if (!IsDebugging) return false;
        switch (key)
        {
            case Key.F5 when mods == ModifierKeys.None: _ = ContinueAsync(); return true;
            case Key.F5 when mods == ModifierKeys.Shift: _ = StopDebugAsync(); return true;
            case Key.F10 when mods == ModifierKeys.None: _ = StepAsync("next"); return true;
            case Key.F11 when mods == ModifierKeys.None: _ = StepAsync("stepIn"); return true;
            case Key.F11 when mods == ModifierKeys.Shift: _ = StepAsync("stepOut"); return true;
        }
        return false;
    }

    // ───────────── The panel (top right of the editor) ─────────────

    private void ShowDebugPanel()
    {
        if (_debugPanel is null) BuildDebugPanel();
        _debugPanel!.Visibility = Visibility.Visible;
        ClearDebugView();
    }

    private void ClearDebugView()
    {
        _debugVars?.Items.Clear();
        _debugStack?.Items.Clear();
    }

    private readonly List<Button> _debugButtons = new();
    private void UpdateDebugButtons()
    {
        foreach (var b in _debugButtons)
        {
            b.IsEnabled = b.Tag is "■" || (_ready && !_stepping && (b.Tag is "⏸" ? _dapThread == null : _dapThread != null));
            b.Opacity = b.IsEnabled ? 1 : .4;
        }
    }

    private void SetDebugState(string text)
    {
        if (_debugState != null) _debugState.ToolTip = _debugState.Text = text;
        UpdateDebugButtons();
    }

    private Button DebugButton(string glyph, string tip, Func<Task> action, string colorKey = "Text")
    {
        var tb = new TextBlock { Text = glyph, FontSize = 14, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        tb.SetResourceReference(TextBlock.ForegroundProperty, colorKey);
        var b = new Button { Tag = glyph, Style = (Style)FindResource("IconButton"), Width = 30, Height = 30, Content = tb, ToolTip = tip, Margin = new Thickness(0, 0, 2, 0) };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += async (_, _) => await action();
        _debugButtons.Add(b);
        return b;
    }

    private void BuildDebugPanel()
    {
        _debugState = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 0, 6) };
        _debugState.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var bar = new WrapPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6),
            Children =
            {
                DebugButton("▶", Loc.T("Continue (F5)"), ContinueAsync, "Ok"),
                DebugButton("⏸", Loc.T("Pause"), PauseAsync),
                DebugButton("↷", Loc.T("Step over (F10)"), () => StepAsync("next")),
                DebugButton("↓", Loc.T("Step into (F11)"), () => StepAsync("stepIn")),
                DebugButton("↑", Loc.T("Step out (Shift+F11)"), () => StepAsync("stepOut")),
                DebugButton("■", Loc.T("Stop (Shift+F5)"), StopDebugAsync, "Err"),
            },
        };
        _debugVars = new TreeView { MinHeight = 108, MaxHeight = 300, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        _debugStack = new ListBox { MaxHeight = 140, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        _debugStack.SetResourceReference(Control.ForegroundProperty, "TextDim");
        _debugStack.SelectionChanged += async (_, _) =>
        {
            if (_debugStack.SelectedItem is ListBoxItem { Tag: JsonObject f } && _dap is not null && _dapThread != null)
            {
                var version = _pauseVersion;
                try { await ShowFrameAsync(f); }
                catch (Exception ex) { if (version == _pauseVersion) DebugNote(ex.Message, true); }
            }
        };
        TextBlock Caption(string t)
        {
            var c = new TextBlock { Text = t, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(4, 8, 0, 2) };
            c.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            return c;
        }
        var details = new StackPanel { Children = { Caption(Loc.T("Variables")), _debugVars, Caption(Loc.T("Call stack")), _debugStack } };
        var content = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_debugState, Dock.Top);
        content.Children.Add(bar);
        content.Children.Add(_debugState);
        content.Children.Add(new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        _debugPanel = new Border
        {
            Child = content, Width = 380, Padding = new Thickness(10, 8, 10, 10), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 18, 0),
        };
        _debugPanel.SetResourceReference(Border.BackgroundProperty, "Panel");
        _debugPanel.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        _debugPanel.Effect = TryFindResource("FloatShadow") as System.Windows.Media.Effects.Effect;
        Panel.SetZIndex(_debugPanel, 60);
        Grid.SetRowSpan(_debugPanel, 3);
        Grid.SetColumnSpan(_debugPanel, 3);
        void FitPanel() => _debugPanel.Width = Math.Clamp(EditorSplitHost.ActualWidth - 24, 0, 380);
        EditorSplitHost.SizeChanged += (_, _) => FitPanel();
        FitPanel();
        EditorSplitHost.Children.Add(_debugPanel);
    }

    // ───────────── Commands ─────────────

    private IEnumerable<PaletteCommand> DebugCommands()
    {
        var group = Loc.T("Debug");
        yield return new("boo.debug", Loc.T("Debug the project"), group, () => _ = StartDebugAsync(), Sc("boo.debug", "F6"),
            Loc.T("debug breakpoint variables step"), () => !IsDebugging && DefaultDebugTarget() is not null);
        yield return new("boo.breakpoint", Loc.T("Toggle breakpoint"), group, ToggleBreakpointAtCaret, Sc("boo.breakpoint", "F9"),
            Loc.T("breakpoint"), () => HasCode);
        yield return new("boo.breakpoints.clear", Loc.T("Remove all breakpoints"), group, () =>
            {
                var files = _breakpoints.Keys.ToList();
                _breakpoints.Clear();
                _bpConditions.Clear();
                RefreshDebugMarks();
                SaveBreakpoints();
                if (_dap is not null) foreach (var f in files) _ = SendBreakpointsAsync(f);
            },
            Sc("boo.breakpoints.clear"), Loc.T("breakpoints clear"), () => _breakpoints.Values.Any(s => s.Count > 0));
        yield return new("boo.debug.stop", Loc.T("Stop debugging"), group, () => _ = StopDebugAsync(), Sc("boo.debug.stop", Loc.T("Shift+F5")),
            Loc.T("stop debug"), () => IsDebugging);
    }

#if DEBUG
    internal async Task<string> DevDebug(string arg)
    {
        var p = arg.Split(' ', 2);
        switch (p[0])
        {
            case "breakpoint": { var q = p[1].Split(':'); var path = Path.GetFullPath(Path.Combine(_vm.Root, q[0])); ToggleBreakpoint(path, int.Parse(q[1])); break; }
            case "start": await StartDebugAsync(p.Length > 1 ? _runTargets.FirstOrDefault(t => t.Name == p[1]) : null); break;
            case "continue": await ContinueAsync(); break;
            case "step": await StepAsync("next"); break;
            case "step-in": await StepAsync("stepIn"); break;
            case "stop": await StopDebugAsync(); break;
        }
        await Task.Delay(300);
        var vars = _debugVars is null ? "" : string.Join(" | ", _debugVars.Items.OfType<TreeViewItem>().SelectMany(s => new[] { s }.Concat(s.Items.OfType<TreeViewItem>()))
            .Select(i => (i.Header as TextBlock)?.Inlines.OfType<System.Windows.Documents.Run>().Aggregate("", (a, r) => a + r.Text) ?? i.Header?.ToString()));
        return $"debugging={IsDebugging} stopped={_debugAt} state={_debugState?.Text} height={_debugVars?.ActualHeight} · {vars}";
    }
#endif
}
