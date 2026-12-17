using System.IO;

namespace Boo.Services;

/// <summary>Log of errors that mustn't interrupt the user but must be diagnosable (%LocalAppData%\BooSight\boo.log).</summary>
public static class BooLog
{
    private static readonly object Gate = new();
    private static readonly string File_ = global::Boo.Services.AppPaths.In("boosight.log");

    public static void Error(string where, Exception ex) => Write($"ERROR {where}: {ex}");

    public static void Info(string text) => Write(text);

    private static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
                // So it doesn't grow forever: past 1 MB it starts again.
                if (File.Exists(File_) && new FileInfo(File_).Length > 1_000_000) File.Delete(File_);
                File.AppendAllText(File_, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}");
            }
        }
        catch { /* el registro nunca debe romper la app */ }
    }
}
