using System.Diagnostics;
using System.IO;
using System.Text;

namespace Boo.Ai;

/// <summary>
/// Launches an agent CLI, passes the message through stdin (avoids quoting and accent problems
/// on the Windows command line) and delivers its output line by line.
/// </summary>
internal static class ProcessRunner
{
    /// <summary>Silence after the final answer to consider the turn over even if the process is still alive.</summary>
    private static readonly TimeSpan IdleAfterResult = TimeSpan.FromSeconds(3);

    /// <param name="finished">
    /// Optional: checked after each line; if it returns true (the last thing was the final answer) and nothing else arrives
    /// within a few seconds, the turn is over even if the process is still alive.
    /// Happens when the agent leaves something in the background (a web server…): that child inherits the output and the process
    /// never «ends». Its output then keeps being read in the background (if nobody reads it, the buffer fills up
    /// and the server blocks) and the process stays in <see cref="BackgroundProcesses"/>.
    /// </param>
    public static async Task<(int ExitCode, string StdErr)> RunAsync(
        string exe, IEnumerable<string> args, string workingDirectory, string stdin,
        Action<string> onStdoutLine, CancellationToken ct, Func<bool>? finished = null,
        System.Threading.Channels.ChannelReader<string>? moreInput = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = CreateStartInfo(exe, args, workingDirectory, env);

        var proc = new Process { StartInfo = psi };
        proc.Start();
        KillOnClose.Add(proc); // if BooSight closes or crashes halfway, it isn't left working on its own (Codex, CLIs)
        bool detached = false;

        try
        {
            await using (ct.Register(() => { try { proc.Kill(entireProcessTree: true); } catch { /* ya terminó */ } }))
            {
                await proc.StandardInput.WriteAsync(stdin);
                if (moreInput is null) proc.StandardInput.Close();
                else
                {
                    // Open input: whatever is written while it works (new messages) reaches it immediately.
                    // It closes when whoever launched it completes the channel (or the process ends).
                    await proc.StandardInput.FlushAsync();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await foreach (var more in moreInput.ReadAllAsync(ct))
                            {
                                await proc.StandardInput.WriteAsync(more);
                                await proc.StandardInput.FlushAsync();
                            }
                        }
                        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
                        try { proc.StandardInput.Close(); } catch { /* ya terminó */ }
                    });
                }

                var stderr = new StringBuilder();
                var errTask = Task.Run(async () =>
                {
                    string? line;
                    while ((line = await proc.StandardError.ReadLineAsync()) is not null)
                        lock (stderr) if (stderr.Length < 8000) stderr.AppendLine(line);
                });

                var pending = proc.StandardOutput.ReadLineAsync();
                while (true)
                {
                    if (finished?.Invoke() == true)
                    {
                        // A final answer has arrived. Normally the process closes right away (end of output).
                        // But an agent may answer and keep going (e.g. Claude Code first handles the notice of
                        // something it left in the background and then your message): if it writes again, the turn continues.
                        // Only after a few seconds of silence is it considered over even if the process is still alive.
                        var idle = Task.Delay(IdleAfterResult, CancellationToken.None);
                        if (await Task.WhenAny(pending, idle) == idle)
                        {
                            // Keep draining the output (if nobody reads it, the buffer fills up and whatever is behind it blocks).
                            var last = pending;
                            _ = Task.Run(async () =>
                            {
                                try { if (await last is not null) while (await proc.StandardOutput.ReadLineAsync() is not null) { } }
                                catch { /* se cerró */ }
                            });
                            if (!proc.HasExited)
                            {
                                detached = true;
                                BackgroundProcesses.Add(proc, workingDirectory);
                            }
                            lock (stderr) return (0, stderr.ToString().Trim());
                        }
                    }

                    var l = await pending;
                    if (l is null) break;
                    if (l.Length > 0) onStdoutLine(l);
                    pending = proc.StandardOutput.ReadLineAsync();
                }

                await errTask;
                await proc.WaitForExitAsync(CancellationToken.None);
                ct.ThrowIfCancellationRequested();
                return (proc.ExitCode, stderr.ToString().Trim());
            }
        }
        finally
        {
            if (!detached) proc.Dispose();
        }
    }

    /// <summary>How an agent is launched: piped input/output, UTF-8, up-to-date PATH and no colours.</summary>
    internal static ProcessStartInfo CreateStartInfo(string exe, IEnumerable<string> args, string workingDirectory,
        IReadOnlyDictionary<string, string>? env)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            // Agents installed with npm are .cmd files and Windows runs them through cmd.exe, which interprets & | < > in
            // unquoted arguments («BatBadBut»): a folder called «x&calc» would run calc. cmd is launched by hand
            // with every argument quoted and without what cmd expands anyway (% !).
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.Arguments = "/d /s /c \"" + string.Join(" ", new[] { exe }.Concat(args).Select(QuoteForCmd)) + "\"";
        }
        else foreach (var a in args) psi.ArgumentList.Add(a);

        // Up-to-date PATH: if something was installed (Node, an agent) with BooSight open, the child finds it.
        psi.Environment["PATH"] = FreshPath();
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;

        // If BooSight was opened from a Claude Code session, the child agent mustn't think it is nested.
        psi.Environment.Remove("CLAUDECODE");
        psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
        // No terminal colours or animations: BooSight shows the text as is.
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["FORCE_COLOR"] = "0";
        psi.Environment["TERM"] = "dumb";
        psi.Environment["CI"] = "1";
        // A permission question waits for the user to answer in BooSight: Claude Code mustn't give up on it first.
        psi.Environment["MCP_TOOL_TIMEOUT"] = "900000";

        return psi;
    }

    /// <summary>
    /// An agent that stays open between messages (Claude Code with stream-json input): written to through stdin, its
    /// output arrives line by line at <paramref name="lines"/>. It runs in a Windows «Job»: if BooSight closes (or crashes),
    /// Windows ends the agent and everything it started, leaving no hung processes.
    /// </summary>
    internal static Process StartPersistent(string exe, IEnumerable<string> args, string workingDirectory,
        IReadOnlyDictionary<string, string>? env, System.Threading.Channels.ChannelWriter<string> lines, StringBuilder stderr)
    {
        var proc = new Process { StartInfo = CreateStartInfo(exe, args, workingDirectory, env) };
        proc.Start();
        KillOnClose.Add(proc);
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync()) is not null)
                {
                    if (line.Length == 0) continue;
#if DEBUG
                    // For debugging (development build only): everything it says, verbatim.
                    try { File.AppendAllText(Services.AppPaths.In("dev", "claude-stream.jsonl"), line + "\n"); } catch (IOException) { }
#endif
                    await lines.WriteAsync(line);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            lines.TryComplete();
        });
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await proc.StandardError.ReadLineAsync()) is not null)
                    lock (stderr) { if (stderr.Length > 8000) stderr.Remove(0, 4000); stderr.AppendLine(line); }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        return proc;
    }

    /// <summary>
    /// The process PATH + the user and machine ones read now from the registry + the folders where agents
    /// install (global npm and ~/.local/bin). That way things installed after opening BooSight are found.
    /// </summary>
    public static string FreshPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var parts = new[]
        {
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
            Path.Combine(appData, "npm"),
            Path.Combine(home, ".local", "bin"),
            // Where language servers leave their executables: dotnet tool, go install, cargo/rustup, LLVM (clangd).
            Path.Combine(home, ".dotnet", "tools"),
            Path.Combine(home, "go", "bin"),
            Path.Combine(home, ".cargo", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LLVM", "bin"),
        };
        return string.Join(Path.PathSeparator, parts
            .SelectMany(p => (p ?? "").Split(Path.PathSeparator))
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Finds an executable on the PATH (tries .exe and .cmd).</summary>
    private static string QuoteForCmd(string a)
    {
        var s = a.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ')
                 .Replace('"', '\'').Replace("%", "％").Replace("!", "ǃ");
        if (s.EndsWith('\\')) s += "\\"; // so the trailing backslash doesn't swallow the closing quote
        return "\"" + s + "\"";
    }

    public static string? FindOnPath(string name)
    {
        foreach (var dir in FreshPath().Split(Path.PathSeparator))
        foreach (var ext in new[] { ".exe", ".cmd", "" })
        {
            try
            {
                var p = Path.Combine(dir.Trim(), name + ext);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { /* entrada rara en el PATH */ }
        }
        return null;
    }

    /// <summary>
    /// Path relative to the project folder, for display. Outside the project it isn't «..\..\..\x»: it's the full path,
    /// with ~ for your user folder («~\.claude\plans\plan.md»).
    /// </summary>
    public static string Rel(string? path, string root)
    {
        if (string.IsNullOrEmpty(path)) return "";
        try
        {
            if (!Path.IsPathRooted(path)) return path;
            var rel = Path.GetRelativePath(root, path);
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(rel)) return rel;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var full = Path.GetFullPath(path);
            return full.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? "~" + full[home.Length..] : full;
        }
        catch { return path; }
    }
}

/// <summary>
/// A Windows «Job» with «kill on close»: the processes added to it (and whatever they launch) die when
/// BooSight ends, even abruptly. That way no orphaned claude.exe or servers are left.
/// </summary>
internal static class KillOnClose
{
    private static readonly Lazy<IntPtr> Job = new(Create);

    public static void Add(Process proc)
    {
        try
        {
            var job = Job.Value;
            if (job != IntPtr.Zero) AssignProcessToJobObject(job, proc.Handle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* ya terminó */ }
    }

    private static IntPtr Create()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        int size = System.Runtime.InteropServices.Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(info, ptr, false);
            SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(ptr); }
        return job; // never closed: it only closes when BooSight ends, and then the processes die
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
