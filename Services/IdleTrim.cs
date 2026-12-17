using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Boo.Services;

/// <summary>
/// BooSight in the background mustn't hold memory another program needs. After two minutes with no BooSight window
/// active, .NET memory is compacted and what isn't in use is returned to Windows; built-in browsers
/// that aren't visible already rest on their own (BrowserView.Rest). Coming back isn't noticeable: whatever is needed
/// is reloaded from disk in milliseconds.
/// </summary>
public static class IdleTrim
{
    private static readonly TimeSpan After = TimeSpan.FromMinutes(2);
    private static DateTime? _since;
    private static bool _trimmed;

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);

    public static void Start(Application app)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) =>
        {
            if (app.Windows.OfType<Window>().Any(w => w.IsActive)) { _since = null; _trimmed = false; return; }
            _since ??= DateTime.Now;
            if (_trimmed || DateTime.Now - _since < After) return;
            _trimmed = true;
            _ = Task.Run(Trim);
        };
        timer.Start();
    }

    /// <summary>Compacts and returns to Windows what isn't used. Logs before and after in rendimiento.log.</summary>
    public static void Trim()
    {
        try
        {
            var before = Environment.WorkingSet;
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            using var me = Process.GetCurrentProcess();
            SetProcessWorkingSetSize(me.Handle, -1, -1);
            Perf.Note(Loc.F("in the background: BooSight goes from {0} to {1} MB of RAM", before / 1048576, Environment.WorkingSet / 1048576));
        }
        catch (Exception ex) { BooLog.Error("free memory", ex); }
    }
}
