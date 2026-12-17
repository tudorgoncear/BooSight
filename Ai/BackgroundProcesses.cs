using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace Boo.Ai;

/// <summary>Something still alive in the background: what is shown in the list (a web server, a watcher…).</summary>
/// <param name="ProjectRoot">Which folder (project of the workspace) it belongs to, if known.</param>
/// <param name="ByAgent">The AI started it from BooSight (otherwise: you, Visual Studio, another terminal…).</param>
public sealed record BackgroundItem(int Pid, string Name, string CommandLine, DateTime Started, IReadOnlyList<int> Ports,
    string? ProjectRoot = null, bool ByAgent = false);

/// <summary>
/// Agent processes still alive after answering because they left something running (a web server,
/// a watcher…). They can be seen and stopped one by one from the project chat, and all of them stop when BooSight closes.
/// </summary>
public static class BackgroundProcesses
{
    private static readonly object Gate = new();
    private static readonly List<(Process Proc, string Root)> Items = [];

    /// <summary>The list changed (one added, one ended, some stopped). Raised from any thread.</summary>
    public static event Action? Changed;

    public static void Add(Process proc, string root)
    {
        lock (Gate) Items.Add((proc, Normalize(root)));
        try
        {
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => Remove(proc);
        }
        catch (InvalidOperationException) { Remove(proc); } // it had already ended
        Changed?.Invoke();
    }

    /// <summary>The claude.exe processes kept open with their conversation: «Stop» on a server doesn't close them.</summary>
    private static readonly HashSet<int> Sessions = [];

    /// <summary>A conversation's process (open between messages). Whatever it starts shows in the list as usual.</summary>
    public static void AddSession(Process proc, string root)
    {
        try { lock (Gate) Sessions.Add(proc.Id); } catch (InvalidOperationException) { return; }
        Add(proc, root);
    }

    private static bool IsSession(Process p)
    {
        try { lock (Gate) return Sessions.Contains(p.Id); } catch { return false; }
    }

    public static int Count(string root)
    {
        var r = Normalize(root);
        lock (Gate) return Items.Count(i => i.Root == r && !HasExited(i.Proc));
    }

    /// <summary>Stops a project's processes (or all of them if root is null), with everything they started.</summary>
    public static void Stop(string? root = null)
    {
        foreach (var p in Agents(root))
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* ya terminó */ }
            Remove(p);
        }
    }

    // ───────────── The list: what is really running ─────────────

    /// <summary>
    /// What is running in a project. The agent (claude.exe…) just waits for its children, so the
    /// bottom-most processes are shown (the server, not the console that launched it), with their ports if they listen on any.
    /// Slow (WMI query): call off the UI thread.
    /// </summary>
    public static IReadOnlyList<BackgroundItem> Snapshot(string root, IReadOnlyList<string>? extras = null)
    {
        var agents = Agents(root);
        var all = ProcessTable();
        var ports = ListeningPorts();
        var result = new List<BackgroundItem>();
        var roots = (extras ?? []).Prepend(root).Select(r => Normalize(r) + "\\").ToList();
        string? RootOf(ProcInfo p) => roots.FirstOrDefault(r =>
            p.ExecutablePath.StartsWith(r, StringComparison.OrdinalIgnoreCase) || p.CommandLine.Contains(r, StringComparison.OrdinalIgnoreCase)
            || p.CommandLine.Contains(r.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))?.TrimEnd('\\');

        foreach (var agent in agents)
        {
            int agentPid;
            try { agentPid = agent.Id; } catch { continue; }

            var tree = Descendants(agentPid, all).Where(p => !IsConsoleHost(p)).ToList();
            bool session = IsSession(agent);
            if (session && all.TryGetValue(agentPid, out var me))
            {
                // The claude.exe of an open conversation starts its MCP servers when it begins: that isn't «something the AI left
                // running». Those born in its first seconds are removed (with their children).
                var mcp = tree.Where(p => p.Parent == agentPid && p.Started <= me.Started.AddSeconds(20)).Select(p => p.Pid).ToHashSet();
                tree.RemoveAll(p => mcp.Contains(p.Pid) || Ancestors(p, all).Any(a => mcp.Contains(a.Pid)));
            }
            // Bottom-most (no children of its own), or listening on a port even if it has children (a server with workers).
            var shown = tree.Where(p => ports.ContainsKey(p.Pid) || !tree.Any(c => c.Parent == p.Pid)).ToList();
            // The workers of a server already in the list add nothing.
            shown.RemoveAll(p => !ports.ContainsKey(p.Pid) && Ancestors(p, all).Any(a => ports.ContainsKey(a.Pid) && tree.Any(t => t.Pid == a.Pid)));

            if (shown.Count == 0) // the agent is still alive without children (or they couldn't be read): show the agent itself
                shown = session ? [] : all.TryGetValue(agentPid, out var self) ? [self] : []; // not the open conversation


            foreach (var p in shown)
                result.Add(new BackgroundItem(p.Pid, p.Name, Shorten(p.CommandLine, p.Name), p.Started,
                    ports.TryGetValue(p.Pid, out var list) ? list : [], RootOf(p), ByAgent: true));
        }

        // In a workspace, the servers and programs of all its projects.
        foreach (var r in (extras ?? []).Prepend(root)) AddProjectServers(r, all, ports, agents, result);
        foreach (var r in (extras ?? []).Prepend(root)) AddProjectApps(r, all, ports, agents, result);
        return result;
    }

    /// <summary>
    /// Running project programs that don't listen on any port (a queue consumer, a worker…):
    /// their executable is in the project's bin, or it is «dotnet …\bin\…\X.dll» / «dotnet run». Tools (build, tests) are not.
    /// </summary>
    private static void AddProjectApps(string root, Dictionary<int, ProcInfo> all, Dictionary<int, List<int>> ports,
        List<Process> agents, List<BackgroundItem> result)
    {
        var rootBack = Normalize(root) + "\\";
        int booPid = Environment.ProcessId;
        var agentPids = new HashSet<int>();
        foreach (var a in agents) { try { agentPids.Add(a.Id); } catch { } }
        var shownPids = result.Select(r => r.Pid).ToHashSet();

        bool InProject(ProcInfo p) => p.Pid != booPid && !agentPids.Contains(p.Pid) &&
            (p.ExecutablePath.StartsWith(rootBack, StringComparison.OrdinalIgnoreCase) || p.CommandLine.Contains(rootBack, StringComparison.OrdinalIgnoreCase));
        bool IsApp(ProcInfo p)
        {
            var cmd = p.CommandLine;
            if (System.Text.RegularExpressions.Regex.IsMatch(cmd, @"testhost|vstest|msbuild|build-server|VBCSCompiler|\sbuild\b|\stest\b|LanguageServer|OmniSharp|csharp-ls",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return false;
            if (p.ExecutablePath.StartsWith(rootBack, StringComparison.OrdinalIgnoreCase))
                return p.ExecutablePath.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) && p.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            return p.Name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
                   && (cmd.Contains(" run", StringComparison.OrdinalIgnoreCase) || cmd.Contains(".dll", StringComparison.OrdinalIgnoreCase));
        }

        foreach (var p in all.Values)
        {
            if (ports.ContainsKey(p.Pid) || shownPids.Contains(p.Pid) || !InProject(p) || !IsApp(p)) continue;
            var chain = Ancestors(p, all).ToList();
            if (chain.Any(a => agentPids.Contains(a.Pid) || shownPids.Contains(a.Pid)) || FromBooSightItself(p, chain, booPid)) continue;
            // If something already listed hangs from it (a server), it is already in the list.
            if (Descendants(p.Pid, all).Any(d => shownPids.Contains(d.Pid))) continue;

            var top = p;
            var described = p;
            foreach (var parent in chain)
            {
                // Never up to the IDE or to a console: the console may be a BooSight terminal (its command line contains
                // the project folder) and «Stop» used to close it with everything inside.
                if (!InProject(parent) || Ides.Contains(parent.Name) || Shells.Contains(parent.Name)) break;
                top = parent;
                if (!Shells.Contains(parent.Name)) described = parent;
            }
            if (!shownPids.Add(top.Pid)) continue;
            shownPids.Add(p.Pid);
            result.Add(new BackgroundItem(top.Pid, p.Name, Shorten(described.CommandLine, described.Name), top.Started, [], root.TrimEnd('\\')));
        }
    }

    /// <summary>
    /// Servers running from the project folder even though BooSight didn't see them start: left by an earlier BooSight,
    /// an agent outside BooSight or you in a terminal. They are the ones listening on a port whose executable or command
    /// points at the project (e.g. «dotnet run --project …\src\Server» and the Server.exe it starts).
    /// The server's port is shown, but «Stop» stops from the first one in the chain (otherwise «dotnet run» would relaunch it).
    /// </summary>
    private static void AddProjectServers(string root, Dictionary<int, ProcInfo> all, Dictionary<int, List<int>> ports,
        List<Process> agents, List<BackgroundItem> result)
    {
        var rootBack = Normalize(root) + "\\";
        var rootFwd = rootBack.Replace('\\', '/');
        int booPid = Environment.ProcessId;
        var agentPids = new HashSet<int>();
        foreach (var a in agents) { try { agentPids.Add(a.Id); } catch { } }
        var shownPids = result.Select(r => r.Pid).ToHashSet();

        bool InProject(ProcInfo p) =>
            p.Pid != booPid && !agentPids.Contains(p.Pid) &&
            (p.ExecutablePath.StartsWith(rootBack, StringComparison.OrdinalIgnoreCase) ||
             p.CommandLine.Contains(rootBack, StringComparison.OrdinalIgnoreCase) ||
             p.CommandLine.Contains(rootFwd, StringComparison.OrdinalIgnoreCase) ||
             p.CommandLine.Contains(rootBack.TrimEnd('\\') + "\"", StringComparison.OrdinalIgnoreCase));

        foreach (var (pid, list) in ports)
        {
            if (shownPids.Contains(pid) || !all.TryGetValue(pid, out var holder) || !InProject(holder)) continue;

            var chain = Ancestors(holder, all).ToList();
            // Things inside BooSight (language servers…) aren't «the AI's»; an agent's are already shown above.
            if (chain.Any(a => agentPids.Contains(a.Pid))) continue;
            if (FromBooSightItself(holder, chain, booPid)) continue;

            // Go up while the parent also belongs to the project: «dotnet run» → Server.exe stops completely.
            var top = holder;
            var described = holder; // the command shown: the highest one that isn't a console («dotnet run …», not «bash -c …»)
            foreach (var parent in chain)
            {
                // Never up to the IDE: «devenv C:\Proj\App.sln» also «belongs to the project», and «Stop» would close Visual Studio.
                // Never to a console either: the console may be a BooSight terminal (its command line contains
                // the project folder) and «Stop» used to close it with everything inside.
                if (!InProject(parent) || Ides.Contains(parent.Name) || Shells.Contains(parent.Name)) break;
                top = parent;
                if (!Shells.Contains(parent.Name)) described = parent;
            }
            if (!shownPids.Add(top.Pid)) continue;
            result.Add(new BackgroundItem(top.Pid, holder.Name, Shorten(described.CommandLine, described.Name), top.Started, list, root.TrimEnd('\\')));
        }
    }

    /// <summary>Stops a process in the list (with what hangs from it). If its agent is left with nothing, it stops too.</summary>
    public static void StopOne(int pid, string root, DateTime? started = null)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            // If it already ended, Windows may have given its number to another process: only stop it if it is the same (same start time).
            if (started is not { } s || Math.Abs((p.StartTime - s).TotalSeconds) <= 2) p.Kill(entireProcessTree: true);
        }
        catch { /* ya terminó */ }

        var all = ProcessTable();
        foreach (var agent in Agents(root))
        {
            int agentPid;
            try { agentPid = agent.Id; } catch { continue; }
            // The agent stops with the last thing it left running… except an open conversation's: that one stays.
            if (agentPid != pid && IsSession(agent)) continue;
            if (agentPid == pid || !Descendants(agentPid, all).Any(p => !IsConsoleHost(p)))
            {
                try { if (!agent.HasExited) agent.Kill(entireProcessTree: true); } catch { }
                Remove(agent);
            }
        }
        Changed?.Invoke();
    }

    private sealed record ProcInfo(int Pid, int Parent, string Name, string CommandLine, DateTime Started, string ExecutablePath);

    /// <summary>Editors and launchers we don't climb through when looking for «the first in the chain».</summary>
    private static readonly HashSet<string> Ides = new(StringComparer.OrdinalIgnoreCase)
    {
        "devenv.exe", "VsDebugConsole.exe", "Code.exe", "Code - Insiders.exe", "Cursor.exe", "Windsurf.exe", "rider64.exe",
        "explorer.exe", "WindowsTerminal.exe", "BooSight.exe",
    };

    /// <summary>
    /// What hangs from BooSight and isn't from its terminals (language servers…) isn't shown. What you start in the
    /// bottom terminal is: it also hangs from BooSight, but through a console.
    /// </summary>
    private static bool FromBooSightItself(ProcInfo p, List<ProcInfo> chain, int booPid)
    {
        int i = chain.FindIndex(a => a.Pid == booPid);
        if (i < 0) return false;
        var child = i == 0 ? p : chain[i - 1]; // the direct child of BooSight in this chain
        return !Shells.Contains(child.Name) && !child.Name.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase)
               && !child.Name.Equals("wsl.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash.exe", "sh.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "conhost.exe",
    };

    private static bool IsConsoleHost(ProcInfo p) => p.Name.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<int, ProcInfo> ProcessTable()
    {
        var map = new Dictionary<int, ProcInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, CommandLine, CreationDate, ExecutablePath FROM Win32_Process");
            foreach (var o in searcher.Get())
            {
                using (o)
                {
                    var pid = Convert.ToInt32(o["ProcessId"]);
                    var created = o["CreationDate"] is string s ? ManagementDateTimeConverter.ToDateTime(s) : DateTime.Now;
                    map[pid] = new ProcInfo(pid, Convert.ToInt32(o["ParentProcessId"]), o["Name"] as string ?? "?",
                        o["CommandLine"] as string ?? "", created, o["ExecutablePath"] as string ?? "");
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException) { /* sin WMI: lista vacía */ }
        return map;
    }

    private static List<ProcInfo> Descendants(int pid, Dictionary<int, ProcInfo> all)
    {
        var result = new List<ProcInfo>();
        var queue = new Queue<int>([pid]);
        var seen = new HashSet<int> { pid };
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            all.TryGetValue(current, out var parent);
            foreach (var child in all.Values.Where(p => p.Parent == current).ToList())
            {
                // Windows reuses PIDs: a «child» born before its parent actually belongs to someone else.
                if (parent is not null && child.Started < parent.Started) continue;
                if (!seen.Add(child.Pid)) continue;
                result.Add(child);
                queue.Enqueue(child.Pid);
            }
        }
        return result;
    }

    private static IEnumerable<ProcInfo> Ancestors(ProcInfo p, Dictionary<int, ProcInfo> all)
    {
        var seen = new HashSet<int>();
        // A parent born after the child is a reused PID (the real parent already died): cut there.
        while (all.TryGetValue(p.Parent, out var parent) && parent.Started <= p.Started && seen.Add(parent.Pid))
        {
            yield return parent;
            p = parent;
        }
    }

    /// <summary>The command line without the executable's full path (reads better: «node server.js --port 5173»).</summary>
    private static string Shorten(string commandLine, string name)
    {
        var cmd = commandLine.Trim();
        if (cmd.Length == 0) return name;
        string rest;
        if (cmd.StartsWith('"'))
        {
            int end = cmd.IndexOf('"', 1);
            rest = end > 0 ? cmd[(end + 1)..] : "";
        }
        else
        {
            int sp = cmd.IndexOf(' ');
            rest = sp > 0 ? cmd[sp..] : "";
        }
        return (Path.GetFileNameWithoutExtension(name) + " " + rest.Trim()).Trim();
    }

    // ───────────── Listening ports per process (to show «localhost:5173») ─────────────

    private const int AfInet = 2, AfInet6 = 23, TcpTableOwnerPidListener = 3;

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

    private static Dictionary<int, List<int>> ListeningPorts()
    {
        var map = new Dictionary<int, List<int>>();
        AddPorts(map, AfInet);
        AddPorts(map, AfInet6);
        foreach (var list in map.Values) list.Sort();
        return map;
    }

    private static void AddPorts(Dictionary<int, List<int>> map, int af)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TcpTableOwnerPidListener, 0);
        if (size <= 0) return;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, af, TcpTableOwnerPidListener, 0) != 0) return;
            int count = Marshal.ReadInt32(buffer);
            // MIB_TCPROW_OWNER_PID: state, localAddr, localPort, remoteAddr, remotePort, pid (6 × 4 = 24 bytes).
            // MIB_TCP6ROW_OWNER_PID: localAddr[16], scope, localPort, remoteAddr[16], scope, remotePort, state, pid (56 bytes).
            int rowSize = af == AfInet ? 24 : 56;
            int portOffset = af == AfInet ? 8 : 20;
            int pidOffset = af == AfInet ? 20 : 52;
            for (int i = 0; i < count; i++)
            {
                var row = buffer + 4 + i * rowSize;
                int raw = Marshal.ReadInt32(row + portOffset);
                int port = ((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF); // network byte order in the low 16 bits
                int pid = Marshal.ReadInt32(row + pidOffset);
                if (!map.TryGetValue(pid, out var list)) map[pid] = list = [];
                if (!list.Contains(port)) list.Add(port);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // ───────────── Internal ─────────────

    private static List<Process> Agents(string? root)
    {
        var r = root is null ? null : Normalize(root);
        lock (Gate) return Items.Where(i => r is null || i.Root == r).Select(i => i.Proc).ToList();
    }

    private static void Remove(Process proc)
    {
        bool removed;
        lock (Gate)
        {
            removed = Items.RemoveAll(i => i.Proc == proc) > 0;
            try { Sessions.Remove(proc.Id); } catch { /* sin id */ }
        }
        if (!removed) return;
        try { proc.Dispose(); } catch { }
        Changed?.Invoke();
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; } catch { return true; }
    }

    private static string Normalize(string root) => Path.GetFullPath(root).TrimEnd('\\').ToLowerInvariant();
}
