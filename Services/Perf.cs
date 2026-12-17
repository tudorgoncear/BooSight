using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text;

namespace Boo.Services;

/// <summary>
/// How long BooSight takes to open and how much memory it uses when idle (%LocalAppData%\BooSight\rendimiento.log).
/// It measures for real, not by eye: startup from when Windows creates the process, and the memory of BooSight's whole process
/// tree (built-in browsers, terminals and language servers count, because the user pays for them).
/// </summary>
public static class Perf
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly List<(string What, long Ms)> Marks = [];
    private static readonly string File_ = global::Boo.Services.AppPaths.In("rendimiento.log");
    private static bool _startupWritten;
    private static System.Windows.Threading.DispatcherTimer? _idleTimer;
    private static int _idleSamples;

    /// <summary>What the process took to reach Main (loading .NET, assemblies…), in ms.</summary>
    private static readonly long BeforeMain = SafeBeforeMain();

    private static long SafeBeforeMain()
    {
        try { return (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds; }
        catch { return 0; }
    }

    /// <summary>Milliseconds since Windows created the process.</summary>
    public static long Now => BeforeMain + Clock.ElapsedMilliseconds;

    public static void Mark(string what)
    {
        lock (Marks) Marks.Add((what, Now));
    }

    /// <summary>The window is now visible: record the whole startup, once.</summary>
    public static void StartupDone()
    {
        if (_startupWritten) return;
        _startupWritten = true;
        Mark("window painted");
        var sb = new StringBuilder();
        sb.Append($"arranque {Now} ms ({(Debugger.IsAttached ? "depurando" : Build)})");
        lock (Marks) foreach (var (what, ms) in Marks) sb.Append($" | {what} {ms}");
        Write(sb.ToString());
    }

    /// <summary>Any milestone with its duration (opening a project, preparing the browser…).</summary>
    public static void Took(string what, long ms) => Write($"{what}: {ms} ms");

    /// <summary>A loose line in the log.</summary>
    public static void Note(string line) => Write(line);

    private static string Build =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    /// <summary>
    /// After a minute without touching anything the memory is logged; again at five. That shows what BooSight uses at rest,
    /// which is what people look at in Task Manager.
    /// </summary>
    public static void WatchIdle()
    {
        _idleTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        { Interval = TimeSpan.FromSeconds(20) };
        _idleTimer.Tick += (_, _) =>
        {
            var idle = Workspace.IdleTime.Current;
            if (idle < TimeSpan.FromSeconds(50)) { _idleSamples = 0; return; }
            if (_idleSamples == 0 || (_idleSamples == 1 && idle >= TimeSpan.FromMinutes(5)))
            {
                _idleSamples++;
                var label = _idleSamples == 1 ? "reposo 1 min" : "reposo 5 min";
                _ = Task.Run(() => Write($"{label}: {Memory()}"));
            }
        };
        _idleTimer.Start();
    }

    /// <summary>Private memory of BooSight and of each process hanging from it, grouped by program.</summary>
    public static string Memory()
    {
        try
        {
            var me = Environment.ProcessId;
            var procs = new List<(int Id, int Parent, string Name, long Private, long Ram)>();
            using (var q = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, PrivatePageCount, WorkingSetSize FROM Win32_Process"))
                foreach (ManagementObject o in q.Get())
                    using (o)
                        procs.Add((Convert.ToInt32(o["ProcessId"]), Convert.ToInt32(o["ParentProcessId"]),
                            (string)o["Name"], Convert.ToInt64(o["PrivatePageCount"]), Convert.ToInt64(o["WorkingSetSize"])));

            var tree = new HashSet<int> { me };
            for (bool grew = true; grew;)
            {
                grew = false;
                foreach (var p in procs)
                    if (!tree.Contains(p.Id) && tree.Contains(p.Parent) && p.Id != p.Parent) grew |= tree.Add(p.Id);
            }

            var mine = procs.Where(p => tree.Contains(p.Id)).ToList();
            long total = mine.Sum(p => p.Private), ram = mine.Sum(p => p.Ram);
            var self = mine.FirstOrDefault(p => p.Id == me);
            var parts = mine.Where(p => p.Id != me)
                .GroupBy(p => p.Name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(g => g.Sum(p => p.Private))
                .Select(g => $"{g.Key}×{g.Count()} {Mb(g.Sum(p => p.Private))}");
            return $"total {Mb(total)} reserved, {Mb(ram)} in RAM | BooSight {Mb(self.Private)} / {Mb(self.Ram)} in RAM (.NET {Mb(GC.GetTotalMemory(false))}) | {string.Join(", ", parts)}";
        }
        catch (Exception ex) { return "couldn't measure: " + ex.Message; }
    }

    private static string Mb(long bytes) => $"{bytes / 1024d / 1024d:0} MB";

    private static void Write(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            if (File.Exists(File_) && new FileInfo(File_).Length > 200_000) File.Delete(File_);
            File.AppendAllText(File_, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch { /* medir nunca debe romper la app */ }
    }
}
