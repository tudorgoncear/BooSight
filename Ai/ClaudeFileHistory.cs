using System.IO;
using System.Text.Json;

namespace Boo.Ai;

/// <summary>
/// Copies Claude Code saves of each file before editing it (so it can «rewind»):
/// ~/.claude/file-history/{session}/{hash}@v{n}, and in the session log
/// (~/.claude/projects/{folder}/{session}.jsonl) some «file-history-snapshot» lines saying which copy belongs to which file.
/// BooSight uses them to mark in the editor what Claude changed in a file when it has no saved changes of its own
/// (conversations from before BooSight saved them) and the project isn't in git.
/// </summary>
public static class ClaudeFileHistory
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Claude Code's sessions folder for a project (C:\a\b → C--a-b).</summary>
    private static string ProjectDir(string root) =>
        Path.Combine(Home, ".claude", "projects",
            string.Concat(Path.GetFullPath(root).TrimEnd('\\').Select(c => char.IsLetterOrDigit(c) ? c : '-')));

    /// <summary>
    /// What the file looked like before the last turn in which Claude Code edited it. Null if Claude hasn't touched it
    /// or its copies are gone. "" if Claude created the file (it didn't exist before).
    /// </summary>
    /// <param name="preferredSession">The current conversation's session, checked first.</param>
    public static string? Before(string root, string fullPath, string? preferredSession)
    {
        try
        {
            var dir = ProjectDir(root);
            if (!Directory.Exists(dir)) return null;
            var rel = Path.GetRelativePath(root, fullPath).Replace('/', '\\');

            // Only the session of the conversation you have open: other days' (or a terminal's) don't count,
            // and if you touched the file after that session, it is yours now and isn't marked.
            if (preferredSession is null) return null;
            var sessionLog = Path.Combine(dir, preferredSession + ".jsonl");
            if (!File.Exists(sessionLog)) return null;
            if (File.Exists(fullPath) && File.GetLastWriteTimeUtc(fullPath) > File.GetLastWriteTimeUtc(sessionLog).AddSeconds(5)) return null;

            foreach (var log in new[] { sessionLog })
            {
                var found = Latest(log, rel);
                if (found is null) continue;
                var (backup, session) = found.Value;
                if (backup is null) return ""; // Claude created it: it didn't exist before (and nobody has touched it since)
                var file = Path.Combine(Home, ".claude", "file-history", session, backup);
                return File.Exists(file) ? Workspace.Checkpoint.Decode(File.ReadAllBytes(file)) : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    /// <summary>The copy of the file's highest version in a session's log.</summary>
    private static (string? Backup, string Session)? Latest(string log, string rel)
    {
        var session = Path.GetFileNameWithoutExtension(log);
        (string? Backup, int Version)? best = null;
        using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!line.StartsWith("{\"type\":\"file-history-snapshot\"", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("snapshot", out var snap) ||
                !snap.TryGetProperty("trackedFileBackups", out var files) || files.ValueKind != JsonValueKind.Object) continue;
            foreach (var f in files.EnumerateObject())
            {
                if (!string.Equals(f.Name.Replace('/', '\\'), rel, StringComparison.OrdinalIgnoreCase)) continue;
                int version = f.Value.TryGetProperty("version", out var v) && v.TryGetInt32(out var n) ? n : 0;
                string? backup = f.Value.TryGetProperty("backupFileName", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
                if (best is null || version >= best.Value.Version) best = (backup, version);
            }
        }
        return best is null ? null : (best.Value.Backup, session);
    }
}
