using System.IO;

namespace Boo.Workspace;

/// <summary>Walks a project's files skipping generated folders, and validates paths.</summary>
public static class ProjectFiles
{
    public static readonly HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages", "__pycache__", ".venv", "venv",
        "dist", ".next", ".angular", ".nuxt", "TestResults", ".taste-skill", ".impeccable",
    };

    public const int MaxFiles = 20_000;

    public static IEnumerable<string> Enumerate(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        int count = 0;
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { continue; }

            foreach (var f in files)
            {
                if (++count > MaxFiles) yield break;
                yield return f;
            }
            foreach (var d in dirs)
                if (!IgnoredDirs.Contains(Path.GetFileName(d))) stack.Push(d);
        }
    }

    /// <summary>Turns a path the AI gives into an absolute path inside the project, or throws if it goes outside.</summary>
    public static string Resolve(string root, string? relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, (relative ?? "").Replace('/', Path.DirectorySeparatorChar).TrimStart('\\', '/')));
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!(full + Path.DirectorySeparatorChar).StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(Loc.F("The path '{0}' is outside the project.", relative));
        return full;
    }

    /// <summary>Like the one above, but also valid if the path falls in one of the project's other folders.</summary>
    public static string Resolve(string root, string? relative, IReadOnlyList<string> extraRoots)
    {
        if (extraRoots.Count == 0) return Resolve(root, relative);
        var rel = (relative ?? "").Replace('/', Path.DirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(rel)) rel = rel.TrimStart('\\', '/');
        var full = Path.GetFullPath(Path.Combine(root, rel));
        if (extraRoots.Prepend(root).Any(r => IsInside(r, full))) return full;
        throw new InvalidOperationException(Loc.F("The path '{0}' is outside the project.", relative));
    }

    /// <summary>Is the path inside that folder (or the folder itself)?</summary>
    public static bool IsInside(string root, string path)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Cheap heuristic: if there's a 0 byte in the first 8 KB, it's binary.</summary>
    public static bool LooksBinary(byte[] bytes) => Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8192)) >= 0;
}
