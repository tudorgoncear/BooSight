using System.IO;
using System.Text.Json;

namespace Boo.Services;

/// <summary>
/// Which project folders you trust. Opening a folder can run its code without you asking: language servers build it
/// (Rust build.rs and macros, MSBuild targets), TypeScript loads the project's own copy, formatters run from its
/// node_modules or .venv, «check on save» builds it, and git obeys its .git/config. For a folder downloaded from someone
/// you don't know, that's arbitrary code. Until you trust it, BooSight opens it in restricted mode: you can read
/// and edit, and nothing of the project runs on its own (Run, the terminal and the AI still do what you ask them to).
/// Trusting a folder also trusts everything inside it.
/// </summary>
public static class ProjectTrust
{
    private static readonly string File_ = AppPaths.In("trusted-folders.json");
    private static readonly object Gate = new();
    private static List<string>? _folders;

    /// <summary>Raised when a folder becomes trusted (open windows turn the paused features back on).</summary>
    public static event Action<string>? Trusted;

    public static bool IsTrusted(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return true;
        var path = Norm(root);
        lock (Gate)
            return Folders().Any(f => path.Equals(f, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    public static void Trust(string root)
    {
        var path = Norm(root);
        lock (Gate)
        {
            if (IsTrusted(path)) return;
            Folders().Add(path);
            Save();
        }
        Trusted?.Invoke(path);
    }

    private static List<string> Folders()
    {
        if (_folders is not null) return _folders;
        try
        {
            if (File.Exists(File_))
                return _folders = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(File_))?.Select(Norm).ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { BooLog.Error("trusted folders", ex); return _folders = []; }
        // First run with this feature: the projects you had already opened in BooSight stay as they were.
        _folders = [.. Workspace.WorkspaceSessionStore.KnownRoots().Select(Norm).Distinct(StringComparer.OrdinalIgnoreCase)];
        Save();
        return _folders;
    }

    private static void Save()
    {
        try
        {
            var tmp = File_ + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_folders, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, File_, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { BooLog.Error("trusted folders (save)", ex); }
    }

    private static string Norm(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch (Exception) { return path; }
    }
}
