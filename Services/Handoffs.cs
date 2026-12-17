using System.IO;
using System.Text;
using System.Text.Json;

namespace Boo.Services;

/// <summary>What the AI writes down before a /clear so the next session picks up where it left off.</summary>
public sealed class Handoff
{
    public string Project { get; set; } = "";
    /// <summary>Where it stopped: what's done and the state of the code.</summary>
    public string State { get; set; } = "";
    /// <summary>What's left, in order.</summary>
    public string Pending { get; set; } = "";
    public List<string> Files { get; set; } = [];
    public string? Agent { get; set; }
    public DateTime SavedAt { get; set; }
    /// <summary>The developer changed it from BooSight (it wins over what the AI wrote).</summary>
    public DateTime? EditedAt { get; set; }
    /// <summary>When a new session picked it up. Null = not yet.</summary>
    public DateTime? UsedAt { get; set; }
}

/// <summary>
/// Session handoffs, one live per project (and the earlier ones, just in case). The AI saves it with save_handoff;
/// Claude Code's SessionStart hook (after /clear or when compacting) requests it from GET /api/handoff and it enters the new session.
/// In between, the developer can read and change it in BooSight.
/// </summary>
public static class Handoffs
{
    private const int KeepPerProject = 10;
    private static readonly object Gate = new();
    private static readonly string FilePath = AppPaths.In("traspasos.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static List<Handoff>? _items;

    /// <summary>One was saved (by the AI or by you). May arrive from any thread.</summary>
    public static event Action<Handoff>? Saved;

    private static List<Handoff> Items
    {
        get
        {
            if (_items is not null) return _items;
            try { _items = File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Handoff>>(File.ReadAllText(FilePath)) ?? [] : []; }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                BooLog.Error("read handoffs", ex);
                _items = [];
            }
            return _items;
        }
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>That project's latest handoff, or null.</summary>
    public static Handoff? Latest(string project)
    {
        lock (Gate) return Items.Where(h => Same(h.Project, project)).MaxBy(h => h.SavedAt);
    }

    /// <summary>Projects with any handoff, newest to oldest.</summary>
    public static IReadOnlyList<Handoff> LatestPerProject()
    {
        lock (Gate)
            return Items.GroupBy(h => h.Project.Trim(), StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.MaxBy(h => h.SavedAt)!)
                        .OrderByDescending(h => h.SavedAt).ToList();
    }

    /// <summary>A new one (from the AI): it becomes the project's live one.</summary>
    public static Handoff Add(string project, string state, string pending, IEnumerable<string>? files, string? agent)
    {
        var h = new Handoff
        {
            Project = project.Trim(), State = state.Trim(), Pending = pending.Trim(),
            Files = files?.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).Distinct().ToList() ?? [],
            Agent = agent, SavedAt = DateTime.Now,
        };
        lock (Gate)
        {
            Items.Add(h);
            // Only the latest ones of each project.
            foreach (var old in Items.Where(x => Same(x.Project, h.Project)).OrderByDescending(x => x.SavedAt).Skip(KeepPerProject).ToList())
                Items.Remove(old);
            Persist();
        }
        Saved?.Invoke(h);
        return h;
    }

    /// <summary>You changed it in BooSight. <paramref name="again"/>: the next session should receive it again.</summary>
    public static void Edit(Handoff h, string state, string pending, bool again)
    {
        lock (Gate)
        {
            h.State = state.Trim();
            h.Pending = pending.Trim();
            h.EditedAt = DateTime.Now;
            if (again) h.UsedAt = null;
            Persist();
        }
    }

    public static void Delete(Handoff h)
    {
        lock (Gate)
        {
            Items.Remove(h);
            // The project's earlier ones mustn't «come back»: the next session starts with no handoff, as the dialog promises.
            foreach (var older in Items.Where(x => Same(x.Project, h.Project) && x.UsedAt is null)) older.UsedAt = DateTime.Now;
            Persist();
        }
    }

    /// <summary>
    /// For the starting session (SessionStart hook): the handoff nobody has picked up yet, as text for the
    /// context, and marks it as picked up. Empty if there's none (or it's more than a week old).
    /// </summary>
    public static string TakeForNewSession(string project)
    {
        Handoff? h;
        lock (Gate)
        {
            h = Items.Where(x => Same(x.Project, project)).MaxBy(x => x.SavedAt);
            if (h is null || h.UsedAt is not null || h.SavedAt < DateTime.Now.AddDays(-7)) return "";
            h.UsedAt = DateTime.Now;
            Persist();
        }
        return Format(h);
    }

    /// <summary>What the new session receives.</summary>
    public static string Format(Handoff h)
    {
        var sb = new StringBuilder();
        sb.Append($"PREVIOUS SESSION HANDOFF in {h.Project} (saved with BooSight on {h.SavedAt:d/M HH:mm}");
        sb.AppendLine(h.EditedAt is { } e ? $"; the developer reviewed it on {e:d/M HH:mm}, and their version wins)." : ").");
        sb.AppendLine("Continue from here; don't repeat what's already done.");
        sb.AppendLine().AppendLine("## State").AppendLine(h.State.Length > 0 ? h.State : "(not written down)");
        sb.AppendLine().AppendLine("## Pending").AppendLine(h.Pending.Length > 0 ? h.Pending : "(nothing)");
        if (h.Files.Count > 0)
            sb.AppendLine().AppendLine("## Files").AppendLine(string.Join("\n", h.Files.Take(15).Select(f => "- " + f)) +
                (h.Files.Count > 15 ? $"\n- (and {h.Files.Count - 15} more)" : ""));
        return sb.ToString();
    }

    private static void Persist()
    {
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Items, Json));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { BooLog.Error("save the handoffs", ex); }
    }
}
