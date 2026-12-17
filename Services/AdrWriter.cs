using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Boo.Models;

namespace Boo.Services;

/// <summary>
/// Architecture documentation that writes itself: turns a project's AI explanations into ADRs
/// (architecture decision records) inside <c>docs/decisiones/</c>, with an index per layer.
///
/// Each decision is a numbered .md (0001-title.md) with context, decision, why, alternatives, consequences, code
/// and the questions asked about it. The numbers don't change even if an explanation is deleted: they're stored in
/// <c>.boo-adr.json</c>. That file existing is what says the project wants its ADRs kept up to date: the editor
/// rewrites them every time an explanation for that project arrives or changes.
/// </summary>
public static class AdrWriter
{
    public const string Folder = "docs/decisiones";
    private const string StateFile = ".boosight-adr.json";
    private const string OldStateFile = ".boo-adr.json"; // from when the app was called Boo

    /// <summary>The ADR state; if only the pre-rename one exists, it's renamed.</summary>
    private static string StatePath(string dir)
    {
        var path = Path.Combine(dir, StateFile);
        var old = Path.Combine(dir, OldStateFile);
        try { if (!File.Exists(path) && File.Exists(old)) File.Move(old, path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return old; }
        return path;
    }
    // ADRs are written in the interface language (dates included).
    private static CultureInfo Culture => Loc.Culture;

    private sealed class State
    {
        /// <summary>Explanation id → ADR number.</summary>
        public Dictionary<string, int> Numbers { get; set; } = [];
        /// <summary>Id → name of the file that was written (to delete or rename it if the title changes).</summary>
        public Dictionary<string, string> Files { get; set; } = [];
        /// <summary>
        /// File name → SHA-256 of what BooSight last wrote there. A file whose content no longer matches was edited by
        /// someone: BooSight never overwrites or deletes it again. Null in states written before this existed.
        /// </summary>
        public Dictionary<string, string>? Hashes { get; set; }
    }

    /// <summary>Does this project have ADRs turned on (have they ever been generated)?</summary>
    public static bool IsEnabled(string root) => File.Exists(StatePath(Path.Combine(root, Folder)));

    /// <summary>
    /// Writes or updates the project's ADRs. Returns the index path (README.md) and how many decisions there are.
    /// Only touches what BooSight wrote: files you put in the folder stay as they are.
    /// </summary>
    public static (string Index, int Count) Write(string root, string project, IEnumerable<Explanation> all)
    {
        var dir = Path.Combine(root, Folder);
        Directory.CreateDirectory(dir);
        var statePath = StatePath(dir);
        var state = Load(statePath);
        // States from before the hashes: the files they list were written by BooSight, so they're trusted once.
        bool legacy = state.Hashes is null && File.Exists(statePath);
        state.Hashes ??= [];
        var kept = new List<string>();

        // May BooSight overwrite or delete this file? Only if it doesn't exist or is exactly as BooSight left it.
        bool Ours(string name)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path)) return true;
            string now;
            try { now = Hash(File.ReadAllBytes(path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            if (state.Hashes.TryGetValue(name, out var wrote)) return wrote == now;
            return legacy && (name == "README.md" || state.Files.ContainsValue(name));
        }
        void Put(string name, string text)
        {
            if (!Ours(name)) { kept.Add(name); return; }
            state.Hashes[name] = WriteIfChanged(Path.Combine(dir, name), text);
        }
        void Drop(string name)
        {
            if (Ours(name)) TryDelete(Path.Combine(dir, name)); else kept.Add(name);
            state.Hashes.Remove(name);
        }

        var items = all.Where(e => string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase))
                       .OrderBy(e => e.CreatedAt).ToList();

        // Stable numbers: existing ones are kept; new ones come after.
        int next = state.Numbers.Count == 0 ? 1 : state.Numbers.Values.Max() + 1;
        foreach (var e in items)
            if (!state.Numbers.ContainsKey(e.Id)) state.Numbers[e.Id] = next++;

        // The state comes from the repository (it's committed to git): only real ADR names inside the folder are accepted.
        // Otherwise someone else's repo could make BooSight delete any file («..\\..\\thesis.docx»).
        foreach (var bad in state.Files.Where(kv => !IsOwnFile(dir, kv.Value)).Select(kv => kv.Key).ToList()) state.Files.Remove(bad);

        var alive = items.Select(e => e.Id).ToHashSet();
        foreach (var gone in state.Files.Keys.Where(id => !alive.Contains(id)).ToList())
        {
            Drop(state.Files[gone]);
            state.Files.Remove(gone);
            state.Numbers.Remove(gone);
        }

        foreach (var e in items)
        {
            int n = state.Numbers[e.Id];
            var name = $"{n:0000}-{Slug(e.Title)}.md";
            if (state.Files.TryGetValue(e.Id, out var old) && old != name)
            {
                // The title changed: rename, unless you edited the old file (then it stays yours, with its name).
                if (!Ours(old)) { kept.Add(old); continue; }
                Drop(old);
            }
            state.Files[e.Id] = name;
            Put(name, Adr(e, n));
        }

        var index = Path.Combine(dir, "README.md");
        Put("README.md", Index(project, items, state));
        if (kept.Count > 0)
            BooLog.Info($"ADRs: left untouched because they were edited by hand: {string.Join(", ", kept.Distinct())}");
        File.WriteAllText(statePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        return (index, items.Count);
    }

    /// <summary>Is it an ADR name written by BooSight («0007-title.md») and inside the folder?</summary>
    private static bool IsOwnFile(string dir, string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{4}-[a-z0-9-]{0,80}\.md$")) return false;
        var full = Path.GetFullPath(Path.Combine(dir, name));
        return full.StartsWith(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    // ───────────── One ADR ─────────────

    private static string Adr(Explanation e, int n)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {n:0000}. {e.Title}");
        sb.AppendLine();
        sb.AppendLine($"- **{Loc.T("Status")}:** {Loc.T("accepted")}");
        sb.AppendLine($"- **{Loc.T("Date")}:** {e.CreatedAt.LocalDateTime.ToString("D", Culture)}, {e.CreatedAt.LocalDateTime:HH:mm}");
        sb.AppendLine($"- **{Loc.T("Layer")}:** {Layers.Get(e.Layer).Label} · **{Loc.T("Type")}:** {Categories.Get(e.Category).Label}");
        sb.AppendLine($"- **{Loc.T("Made by")}:** {e.Agent}");
        if (e.Files.Count > 0)
            sb.AppendLine($"- **{Loc.T("Files")}:** {string.Join(", ", e.Files.Select(f => $"`{f}`"))}");
        sb.AppendLine();

        Section(sb, Loc.T("Context"), e.Context);
        Section(sb, Loc.T("Decision"), e.Decision);
        if (!string.IsNullOrWhiteSpace(e.Reasoning))
        {
            sb.AppendLine("## " + Loc.T("Why"));
            sb.AppendLine();
            sb.AppendLine(e.Reasoning.Trim());
            sb.AppendLine();
        }
        Section(sb, Loc.T("Alternatives ruled out"), e.Alternatives);
        Section(sb, Loc.T("Consequences"), e.Tradeoffs);

        if (!string.IsNullOrWhiteSpace(e.CodeSnippet))
        {
            sb.AppendLine("## " + Loc.T("Code"));
            sb.AppendLine();
            sb.AppendLine($"```{e.CodeLanguage ?? ""}");
            sb.AppendLine(e.CodeSnippet.TrimEnd());
            sb.AppendLine("```");
            sb.AppendLine();
        }

        var answered = e.Questions.Where(q => !string.IsNullOrWhiteSpace(q.Answer)).ToList();
        if (answered.Count > 0)
        {
            sb.AppendLine("## " + Loc.T("Questions asked about it"));
            sb.AppendLine();
            foreach (var q in answered)
            {
                sb.AppendLine($"**{q.Text.Trim()}**");
                sb.AppendLine();
                sb.AppendLine(q.Answer!.Trim());
                sb.AppendLine();
            }
        }

        sb.AppendLine("---");
        sb.AppendLine("<sub>" + Loc.F("Written by BooSight from the AI's explanation (id `{0}`). It regenerates itself: don't edit it by hand.", e.Id) + "</sub>");
        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        sb.AppendLine($"## {title}");
        sb.AppendLine();
        sb.AppendLine(text.Trim());
        sb.AppendLine();
    }

    // ───────────── The index ─────────────

    private static string Index(string project, List<Explanation> items, State state)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + Loc.F("Architecture decisions of {0}", project));
        sb.AppendLine();
        sb.AppendLine(Loc.T("The story of why this project is the way it is, told by the AIs that programmed it and collected by " +
                            "[BooSight](https://boosight.com). If you're new, start here: each decision explains what was done, why, " +
                            "what was ruled out and what it costs."));
        sb.AppendLine();
        sb.AppendLine(Loc.F("**{0} decisions** · up to date as of {1}. ", items.Count, DateTime.Now.ToString("D", Culture)) +
                      Loc.T("BooSight updates them every time an AI explains a new decision: don't edit these files by hand."));
        sb.AppendLine();

        foreach (var layer in Layers.All)
        {
            var inLayer = items.Where(e => Layers.Get(e.Layer).Key == layer.Key).OrderByDescending(e => e.CreatedAt).ToList();
            if (inLayer.Count == 0) continue;
            sb.AppendLine($"## {layer.Label}");
            sb.AppendLine();
            foreach (var e in inLayer)
            {
                int n = state.Numbers[e.Id];
                sb.AppendLine($"- [{n:0000}. {e.Title}]({Uri.EscapeDataString(state.Files[e.Id])}) — " +
                              $"{e.CreatedAt.LocalDateTime.ToString("d MMM yyyy", Culture)} · {Categories.Get(e.Category).Label}");
            }
            sb.AppendLine();
        }

        if (items.Count > 0)
        {
            sb.AppendLine("## " + Loc.T("In order, from first to last"));
            sb.AppendLine();
            foreach (var e in items)
                sb.AppendLine($"{state.Numbers[e.Id]}. [{e.Title}]({Uri.EscapeDataString(state.Files[e.Id])})");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    // ───────────── Utilities ─────────────

    private static State Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(path)) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>Only writes if it changed: that way git sees no fake changes and the editor doesn't reload for nothing.</summary>
    /// <summary>Returns the hash of what's in the file afterwards.</summary>
    private static string WriteIfChanged(string path, string text)
    {
        var bytes = new UTF8Encoding(false).GetBytes(text.ReplaceLineEndings("\n"));
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) File.WriteAllBytes(path, bytes);
        return Hash(bytes);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Slug(string title)
    {
        var s = Categories.RemoveAccents(title.ToLowerInvariant());
        s = Regex.Replace(s, "[^a-z0-9]+", "-").Trim('-');
        if (s.Length > 60) s = s[..60].TrimEnd('-');
        return s.Length == 0 ? "decision" : s;
    }
}
