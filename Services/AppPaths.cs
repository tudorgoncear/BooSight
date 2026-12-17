using System.IO;

namespace Boo.Services;

/// <summary>
/// Where BooSight stores its things: %LocalAppData%\BooSight. The app used to be called Boo and used %LocalAppData%\Boo;
/// the first time BooSight starts it copies that folder (explanations, settings, conversations, glossary, browser
/// sessions…) and leaves the old one as it was, just in case. You can delete it by hand whenever you like.
/// </summary>
public static class AppPaths
{
    public const string Name = "BooSight";

    /// <summary>%LocalAppData%\BooSight</summary>
    public static string DataDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);

    /// <summary>%LocalAppData%\Boo, the one from before the rename.</summary>
    public static string OldDataDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Boo");

    /// <summary>A path inside the data folder.</summary>
    public static string In(params string[] parts) => Path.Combine([DataDir, .. parts]);

    // What can be regenerated and only takes space: not copied.
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache",
        "CacheStorage", "ScriptCache", "Crashpad", "jit", "dev",
    };

    /// <summary>
    /// First thing in Main: if Boo's folder hasn't been copied yet, it's copied (Boo's files win over whatever
    /// a half-finished earlier startup created). Never deletes the old folder. The «copiado-desde-boo.txt» marker
    /// says it's done; if it's cut off halfway, it's repeated in full next time.
    /// Returns true if it copied (to note it in the log).
    /// </summary>
    public static bool MigrateFromBoo()
    {
        try
        {
            var marker = In("copiado-desde-boo.txt");
            if (File.Exists(marker) || !File.Exists(Path.Combine(OldDataDir, "settings.json"))) return false;
            // Only the first time is whatever exists overwritten (the first run's factory settings). If that time it
            // was cut off halfway, on retry only what's missing is copied: BooSight's new data isn't touched.
            var attempt = In("migrando-desde-boo.txt");
            bool first = !File.Exists(attempt);
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(attempt, DateTime.Now.ToString("O"));
            Copy(new DirectoryInfo(OldDataDir), DataDir, overwrite: first);
            var oldLog = In("boo.log");
            if (File.Exists(oldLog) && !File.Exists(In("boosight.log"))) File.Move(oldLog, In("boosight.log"));
            File.WriteAllText(marker,
                Loc.F("Copied from {0} on {1:yyyy-MM-dd HH:mm}.\nThe old folder was left as it was: you can delete it whenever you like.\n", OldDataDir, DateTime.Now));
            try { File.Delete(attempt); } catch (IOException) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false; // something locked: try again the next time you open BooSight
        }
    }

    private static void Copy(DirectoryInfo from, string to, bool overwrite)
    {
        Directory.CreateDirectory(to);
        foreach (var f in from.EnumerateFiles())
        {
            var target = Path.Combine(to, f.Name);
            if (!overwrite && File.Exists(target)) continue;
            try { f.CopyTo(target, overwrite); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* bloqueado (un archivo del navegador en uso): se salta */ }
        }
        foreach (var d in from.EnumerateDirectories())
            if (!SkipDirs.Contains(d.Name) && (d.Attributes & FileAttributes.ReparsePoint) == 0)
                Copy(d, Path.Combine(to, d.Name), overwrite);
    }
}
