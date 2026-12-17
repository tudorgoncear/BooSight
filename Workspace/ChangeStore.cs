using System.IO;
using System.Text.Json;

namespace Boo.Workspace;

/// <summary>
/// Saves each turn's changes (how each file was before and how it ended up) in
/// %LocalAppData%\BooSight\changes\{id}\, so their diffs can be seen in past conversations,
/// even if BooSight was closed or the file changed again later. Deleted after 90 days.
/// </summary>
public static class ChangeStore
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(90);

    private static string Dir => global::Boo.Services.AppPaths.In("changes");

    private sealed record Entry(string RelPath, ChangeKind Kind, int Added, int Removed, string? Before, string? After);

    /// <summary>Saves a turn's changes and returns its id (null if it couldn't).</summary>
    public static string? Save(IReadOnlyList<FileChange> changes)
    {
        try
        {
            var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24];
            var dir = Path.Combine(Dir, id);
            Directory.CreateDirectory(dir);

            var entries = new List<Entry>();
            for (int i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                string? before = null, after = null;
                if (c.Before is not null)
                {
                    before = $"{i}.before";
                    File.WriteAllBytes(Path.Combine(dir, before), c.Before);
                }
                // How it was when the turn ended (right now): that way tomorrow's diff is this turn's, not today's.
                var now = c.After ?? (File.Exists(c.FullPath) ? File.ReadAllBytes(c.FullPath) : null);
                if (now is not null)
                {
                    after = $"{i}.after";
                    File.WriteAllBytes(Path.Combine(dir, after), now);
                }
                entries.Add(new Entry(c.RelPath, c.Kind, c.Added, c.Removed, before, after));
            }
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(entries));
            Prune();
            return id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // without saving the changes work can carry on; there just won't be a diff in the history
        }
    }

    /// <summary>A turn's saved changes, or null if they're gone.</summary>
    public static List<FileChange>? Load(string id, string root)
    {
        try
        {
            var dir = Path.Combine(Dir, id);
            var manifest = Path.Combine(dir, "manifest.json");
            if (!File.Exists(manifest)) return null;
            var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(manifest)) ?? [];
            byte[]? Read(string? name) => name is null ? null : File.ReadAllBytes(Path.Combine(dir, name));
            return entries.Select(e => new FileChange(root, e.RelPath, e.Kind, Read(e.Before), e.Added, e.Removed, Read(e.After) ?? [])).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void Prune()
    {
        foreach (var dir in Directory.GetDirectories(Dir))
        {
            try
            {
                if (DateTime.Now - Directory.GetCreationTime(dir) > KeepFor) Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
