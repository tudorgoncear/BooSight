using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Boo.Ai;

/// <summary>
/// How much is left of the ChatGPT subscription Codex uses. Codex has no «/usage» you can ask without
/// spending, but each answer leaves in its history (~/.codex/sessions/…/rollout-*.jsonl) the limits as the
/// server sent them: «primary» (the 5-hour window) and «secondary» (the week), with the % used and when they reset.
/// The latest one is read. It is from the end of Codex's last answer (not now): if the window has
/// reset since then, it counts as 0%.
/// </summary>
public static class CodexUsage
{
    /// <summary>The limits and when they are from (null if there's no Codex or it has never answered).</summary>
    public static Task<(IReadOnlyList<UsageLimit> Limits, DateTime At)?> FetchAsync() => Task.Run(Read);

    private static string Home()
    {
        var env = Environment.GetEnvironmentVariable("CODEX_HOME");
        return !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }

    private static (IReadOnlyList<UsageLimit>, DateTime)? Read()
    {
        try
        {
            var sessions = Path.Combine(Home(), "sessions");
            if (!Directory.Exists(sessions)) return null;
            // Newest first (folders are year/month/day: looking at the last few days is enough).
            var files = new DirectoryInfo(sessions).EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(8);
            foreach (var f in files)
                if (LastLimits(f.FullName) is { } found) return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static (IReadOnlyList<UsageLimit>, DateTime)? LastLimits(string file)
    {
        string[] lines;
        try
        {
            // Codex keeps it open while working: read it without locking it.
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            lines = sr.ReadToEnd().Split('\n');
        }
        catch (IOException) { return null; }
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (!line.Contains("rate_limits", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (Find(root, "rate_limits") is not { ValueKind: JsonValueKind.Object } rl) continue;
                var at = root.TryGetProperty("timestamp", out var ts) && ts.ValueKind == JsonValueKind.String && DateTime.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
                    ? t : File.GetLastWriteTimeUtc(file);
                var limits = new List<UsageLimit>();
                foreach (var name in new[] { "primary", "secondary" })
                    if (rl.TryGetProperty(name, out var w) && w.ValueKind == JsonValueKind.Object && Window(w, at) is { } limit)
                        limits.Add(limit);
                if (limits.Count > 0) return (limits, at.ToLocalTime());
            }
            catch (JsonException) { }
        }
        return null;
    }

    /// <summary>Property <paramref name="name"/> at any level (depending on the version, it's under «payload» or «msg»).</summary>
    private static JsonElement? Find(JsonElement e, string name, int depth = 0)
    {
        if (depth > 5 || e.ValueKind != JsonValueKind.Object) return null;
        if (e.TryGetProperty(name, out var direct)) return direct;
        foreach (var p in e.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.Object && Find(p.Value, name, depth + 1) is { } found) return found;
        return null;
    }

    private static UsageLimit? Window(JsonElement w, DateTime atUtc)
    {
        if (!w.TryGetProperty("used_percent", out var up) || !up.TryGetDouble(out var used)) return null;
        int minutes = w.TryGetProperty("window_minutes", out var wm) && wm.TryGetInt32(out var m) ? m : 0;
        DateTime? resets = null;
        if (w.TryGetProperty("resets_at", out var ra) && ra.TryGetInt64(out var unix)) resets = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
        else if (w.TryGetProperty("resets_in_seconds", out var rs) && rs.TryGetInt64(out var secs)) resets = atUtc.AddSeconds(secs);
        // It has reset since the last answer: start from zero.
        if (resets is { } r && r <= DateTime.UtcNow) { used = 0; resets = null; }
        var label = minutes is > 0 and <= 24 * 60 ? (minutes % 60 == 0 ? Loc.F("{0} h", minutes / 60) : Loc.F("{0} min", minutes))
            : minutes >= 6 * 24 * 60 ? Loc.T("Week") : Loc.T("Limit");
        return new UsageLimit(label, (int)Math.Round(used), resets is { } at ? When(at.ToLocalTime()) : null);
    }

    /// <summary>«at 15:40» if today, «on Dec 18 at 09:12» otherwise.</summary>
    private static string When(DateTime local) =>
        local.Date == DateTime.Today
            ? Loc.F("at {0:HH:mm}", local)
            : Loc.F("on {0} at {1:HH:mm}", local.ToString(Loc.T("MMM d"), Loc.Culture).TrimEnd('.'), local);
}
