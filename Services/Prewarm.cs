using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Windows.Threading;

namespace Boo.Services;

/// <summary>
/// What's prepared in the background before you ask, so opening a project is instant.
/// It starts once the window is visible and BooSight is idle, and none of this starts processes that keep eating memory:
/// it only gets the first-time work done (compiling the editor's code, finding the AIs, reading the disk).
/// </summary>
public static class Prewarm
{
    /// <summary>Folder for the compilation profiles (what BooSight used last time, to compile it ahead).</summary>
    private static readonly string JitDir = global::Boo.Services.AppPaths.In("jit");

    /// <summary>
    /// Right at the start of Main: the code used at last startup is compiled on other cores meanwhile
    /// (instead of being compiled one piece at a time on the window thread as needed).
    /// </summary>
    public static void StartupProfile()
    {
        // Command-line tasks (--export, --connect…) open no window: they would record a useless profile.
        if (Environment.GetCommandLineArgs().Any(a => a is "--export" or "--connect" or "--novedades")) return;
        try
        {
            Directory.CreateDirectory(JitDir);
            ProfileOptimization.SetProfileRoot(JitDir);
            ProfileOptimization.StartProfile("arranque.jit");
        }
        catch { /* sin perfil arranca igual, solo algo más lento */ }
    }

    /// <summary>With the window painted and BooSight idle, prepare what's needed to open a project.</summary>
    public static void AfterStartup(Dispatcher dispatcher, SettingsStore settings, ExplanationStore store)
    {
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(1.2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var clock = Stopwatch.StartNew();

            // 1) The editor and the chat: what was compiled when opening a project last time is compiled now, on background threads.
            //    (The profile keeps recording: whatever is used when actually opening is noted for next time.)
            try { ProfileOptimization.StartProfile("project.jit"); } catch { }

            // 2) Which AIs are installed (Claude Code, Codex, Ollama…): finding them takes a while and doesn't change from one minute to the next.
            Ai.ProviderCatalog.Prefetch(settings, store);

            // 3) The built-in browser's environment (without opening any page: that would start processes).
            _ = WebViews.EnvironmentAsync();

            // 4) The last project: its folder tree into the disk cache, so the explorer shows up instantly.
            var last = Workspace.WorkspaceSessionStore.Recent().OrderByDescending(r => r.LastUsed).Select(r => r.Root).FirstOrDefault();
            if (last is not null && Directory.Exists(last))
                _ = Task.Run(() =>
                {
                    var files = WarmFolder(last, 4000);
                    Perf.Note(Loc.F("prepared in the background in {0} ms ({1} entries of {2})", clock.ElapsedMilliseconds, files, Path.GetFileName(last)));
                });
        };
        timer.Start();
    }

    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "bin", "obj", ".vs", "dist", "build", "target", ".next", ".venv", "venv", "__pycache__",
    };

    /// <summary>Walks the folder (without dependency and build folders) up to <paramref name="max"/> entries.</summary>
    private static int WarmFolder(string root, int max)
    {
        int count = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        try
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            while (pending.Count > 0 && count < max)
            {
                var dir = pending.Pop();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir); } catch { continue; }
                foreach (var e in entries)
                {
                    if (++count >= max) break;
                    if (Directory.Exists(e) && !Skip.Contains(Path.GetFileName(e))) pending.Push(e);
                }
            }
        }
        catch { }
        finally { Thread.CurrentThread.Priority = ThreadPriority.Normal; }
        return count;
    }
}
