using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace Boo.Ai;

/// <summary>A group of what takes up the context: «File reads», «Command output»…</summary>
public sealed record TokenCategory(string Name, long Tokens, int Count, string Hint);

/// <summary>One specific thing that takes up a lot: «Read Services/Orders.cs», «Bash: npm test»…</summary>
public sealed record TokenItem(string Category, string Label, long Tokens, int Count);

/// <summary>How a Claude Code session is doing: context used, what fills it and how much has been spent.</summary>
public sealed record SessionUsage(
    string Id, string File, DateTime Started, DateTime LastActivity, string? Model,
    long ContextTokens, long ContextWindow, int Turns, int Compactions,
    long SpentFresh, long SpentCacheWrite, long SpentCacheRead, long SpentOutput, long SubagentTokens,
    long BaseTokens, IReadOnlyList<TokenCategory> Categories, IReadOnlyList<TokenItem> TopItems, string? FirstPrompt)
{
    public double Percent => ContextWindow <= 0 ? 0 : Math.Min(100, ContextTokens * 100.0 / ContextWindow);
    public long SpentTotal => SpentFresh + SpentCacheWrite + SpentCacheRead + SpentOutput;
}

/// <summary>
/// Reads Claude Code's sessions (~/.claude/projects/{folder}/{session}.jsonl). Each answer carries its «usage»:
/// input_tokens + cache_creation_input_tokens + cache_read_input_tokens is what the context held at that moment.
/// What fills it is estimated from each item's size (≈ 4 characters per token) and scaled to the real total.
/// Read-only: touches nothing of Claude Code's.
/// </summary>
public static class ClaudeSessions
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Claude Code's sessions folder for a project (C:\a\b → C--a-b).</summary>
    public static string ProjectDir(string root) =>
        Path.Combine(Home, ".claude", "projects",
            string.Concat(Path.GetFullPath(root).TrimEnd('\\').Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-'))); // like Claude Code: accented letters and ñ also become «-»

    /// <summary>That project's sessions, newest first.</summary>
    public static IReadOnlyList<FileInfo> Sessions(string root, int take = 20)
    {
        try
        {
            var dir = new DirectoryInfo(ProjectDir(root));
            if (!dir.Exists) return [];
            return dir.GetFiles("*.jsonl").Where(f => f.Length > 0).OrderByDescending(f => f.LastWriteTimeUtc).Take(take).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static readonly Dictionary<string, (long Length, DateTime Write, SessionUsage Usage)> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The project's most recent session (the one you have open), or null if none.</summary>
    public static SessionUsage? Current(string root) => Sessions(root, 1) is [var f] ? Analyze(f.FullName, root) : null;

    /// <summary>Analyses a session (cached: if the file hasn't changed, it isn't read again).</summary>
    public static SessionUsage? Analyze(string file, string root)
    {
        try
        {
            var info = new FileInfo(file);
            lock (Cache)
                if (Cache.TryGetValue(file, out var hit) && hit.Length == info.Length && hit.Write == info.LastWriteTimeUtc) return hit.Usage;
            var usage = Parse(file, root);
            if (usage is not null) lock (Cache) Cache[file] = (info.Length, info.LastWriteTimeUtc, usage);
            return usage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Services.BooLog.Error("read the Claude Code session", ex);
            return null;
        }
    }

    // ───────────────────────────── Reading ─────────────────────────────

    private sealed class Pending(string category, string label)
    {
        public string Category = category;
        public string Label = label;
    }

    private static readonly string CatRead = Loc.T("File reads"), CatBash = Loc.T("Command output"), CatImages = Loc.T("Screenshots and images"),
        CatSearch = Loc.T("Searches"), CatWeb = Loc.T("Web pages"), CatMcp = Loc.T("MCP tools"), CatAgents = Loc.T("Subagents"),
        CatWrites = Loc.T("What the AI writes to files"), CatUser = Loc.T("Your messages"), CatReplies = Loc.T("AI replies"), CatOther = Loc.T("Other tools");

    private static readonly Dictionary<string, string> Hints = new()
    {
        [CatRead] = Loc.T("Whole files the AI has read. Big ones weigh a lot: ask it to read only the part it needs."),
        [CatBash] = Loc.T("What commands print (tests, builds, logs). Long output stays in the context until /clear."),
        [CatImages] = Loc.T("Screenshots and images: each one takes about as much as a few pages of text."),
        [CatSearch] = Loc.T("Results from Grep, Glob and folder listings."),
        [CatWeb] = Loc.T("Pages it has read or searched on the internet."),
        [CatMcp] = Loc.T("Replies from MCP tools (BooSight, browser…)."),
        [CatAgents] = Loc.T("What subagents return (their internal work doesn't count here: it lives in their own context)."),
        [CatWrites] = Loc.T("The code the AI writes or changes also stays in the context."),
        [CatUser] = Loc.T("What you have written to it."),
        [CatReplies] = Loc.T("What the AI has answered you."),
        [CatOther] = Loc.T("The rest of the tools."),
    };

    private static SessionUsage? Parse(string file, string root)
    {
        var tools = new Dictionary<string, Pending>();           // tool_use_id → what it was
        var items = new List<(string Cat, string Label, long Chars, long ImageTokens)>(); // since the last /compact
        var seenMessages = new HashSet<string>();               // answers come repeated in blocks
        long fresh = 0, cacheWrite = 0, cacheRead = 0, output = 0, subagents = 0;
        long context = 0, firstContext = -1, firstPromptChars = 0;
        int turns = 0, compactions = 0;
        string? model = null, firstPrompt = null;
        DateTime started = DateTime.MinValue, last = DateTime.MinValue;

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length < 2) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
            using (doc)
            {
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) continue;
                if (Str(r, "timestamp") is { } ts && DateTime.TryParse(ts, out var t))
                {
                    t = t.ToLocalTime();
                    if (started == DateTime.MinValue) started = t;
                    last = t;
                }
                // Compacting starts a new context: what came before no longer takes space.
                if (Str(r, "subtype") == "compact_boundary" || (r.TryGetProperty("isCompactSummary", out var cs) && cs.ValueKind == JsonValueKind.True))
                {
                    if (Str(r, "subtype") == "compact_boundary") compactions++;
                    items.Clear();
                    firstContext = -1;
                }
                bool side = r.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True;
                if (!r.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) continue;
                var type = Str(r, "type");

                if (type == "assistant")
                {
                    var id = Str(msg, "id");
                    if (msg.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object && (id is null || seenMessages.Add(id)))
                    {
                        long inp = Num(u, "input_tokens"), cw = Num(u, "cache_creation_input_tokens"), cr = Num(u, "cache_read_input_tokens"), o = Num(u, "output_tokens");
                        fresh += inp; cacheWrite += cw; cacheRead += cr; output += o;
                        if (side) subagents += inp + cw + cr + o;
                        else
                        {
                            context = inp + cw + cr + o;
                            if (firstContext < 0) firstContext = inp + cw + cr;
                            turns++;
                            if (Str(msg, "model") is { } m && !m.StartsWith('<')) model = m;
                        }
                    }
                    if (side || !msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                    foreach (var block in content.EnumerateArray())
                    {
                        switch (Str(block, "type"))
                        {
                            case "text":
                                items.Add((CatReplies, Loc.T("Replies"), Str(block, "text")?.Length ?? 0, 0));
                                break;
                            case "tool_use":
                                var name = Str(block, "name") ?? "?";
                                var input = block.TryGetProperty("input", out var inEl) ? inEl : default;
                                var (cat, label) = Describe(name, input, root);
                                if (Str(block, "id") is { } toolId) tools[toolId] = new Pending(cat, label);
                                // What it writes to files travels in the call itself.
                                if (name is "Write" or "Edit" or "MultiEdit" or "NotebookEdit")
                                    items.Add((CatWrites, label, input.ValueKind == JsonValueKind.Undefined ? 0 : input.GetRawText().Length, 0));
                                break;
                        }
                    }
                }
                else if (type == "user" && !side)
                {
                    if (!msg.TryGetProperty("content", out var content)) continue;
                    if (content.ValueKind == JsonValueKind.String)
                    {
                        var text = content.GetString() ?? "";
                        items.Add((CatUser, Loc.T("Your messages"), text.Length, 0));
                        if (firstPrompt is null && !text.StartsWith('<')) { firstPrompt = text; firstPromptChars = text.Length; }
                        continue;
                    }
                    if (content.ValueKind != JsonValueKind.Array) continue;
                    foreach (var block in content.EnumerateArray())
                    {
                        switch (Str(block, "type"))
                        {
                            case "text":
                                var text = Str(block, "text") ?? "";
                                items.Add((CatUser, Loc.T("Your messages"), text.Length, 0));
                                if (firstPrompt is null && !text.StartsWith('<')) { firstPrompt = text; firstPromptChars = text.Length; }
                                break;
                            case "image":
                                items.Add((CatImages, Loc.T("Image you pasted"), 0, ImageTokens(block)));
                                break;
                            case "tool_result":
                                var what = Str(block, "tool_use_id") is { } tid && tools.TryGetValue(tid, out var p) ? p : new Pending(CatOther, Loc.T("Tool"));
                                var (chars, images) = ResultSize(block);
                                if (chars > 0) items.Add((what.Category, what.Label, chars, 0));
                                if (images > 0) items.Add((CatImages, what.Label, 0, images));
                                break;
                        }
                    }
                }
            }
        }

        if (turns == 0) return null;

        // The fixed part: Claude Code's instructions, tools, MCP and CLAUDE.md (the first answer's context, minus your first message).
        long baseTokens = Math.Max(0, firstContext - firstPromptChars / 4);
        // The rest, estimated by size and scaled so it adds up to the real total.
        var estimates = items.Select(i => (i.Cat, i.Label, Tokens: i.Chars / 4 + i.ImageTokens)).ToList();
        long estimated = estimates.Sum(e => e.Tokens);
        long variable = Math.Max(0, context - baseTokens);
        double scale = estimated > 0 ? (double)variable / estimated : 0;
        scale = Math.Clamp(scale, 0.25, 4); // if the estimate is way off, better not distort it completely

        var categories = estimates.GroupBy(e => e.Cat)
            .Select(g => new TokenCategory(g.Key, (long)(g.Sum(e => e.Tokens) * scale), g.Count(), Hints.GetValueOrDefault(g.Key, "")))
            .Where(c => c.Tokens > 0)
            .Prepend(new TokenCategory(Loc.T("Fixed at the start"), baseTokens, 1,
                Loc.T("Claude Code's instructions, the tools (MCP ones too) and your CLAUDE.md. It's in every message; it only goes down by removing tools or shortening CLAUDE.md.")))
            .OrderByDescending(c => c.Tokens).ToList();

        var top = estimates.Where(e => e.Cat != CatUser && e.Cat != CatReplies)
            .GroupBy(e => (e.Cat, e.Label))
            .Select(g => new TokenItem(g.Key.Cat, g.Key.Label, (long)(g.Sum(e => e.Tokens) * scale), g.Count()))
            .OrderByDescending(i => i.Tokens).Take(25).ToList();

        long window = WindowFor(model, context);
        return new SessionUsage(Path.GetFileNameWithoutExtension(file), file, started, last, model, context, window, turns, compactions,
            fresh, cacheWrite, cacheRead, output, subagents, baseTokens, categories, top, firstPrompt?.Trim());
    }

    /// <summary>The model's context size: 200,000, or 1 million if the session has already gone past 200,000.</summary>
    private static long WindowFor(string? model, long used) =>
        used > 200_000 || model?.Contains("[1m]", StringComparison.OrdinalIgnoreCase) == true ? 1_000_000 : 200_000;

    private static (string Category, string Label) Describe(string tool, JsonElement input, string root)
    {
        string? Arg(string name) => input.ValueKind == JsonValueKind.Object ? Str(input, name) : null;
        string Rel(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return "?";
            return ProcessRunner.Rel(p, root);
        }
        static string Cut(string s, int n) { s = s.ReplaceLineEndings(" ").Trim(); return s.Length > n ? s[..(n - 1)] + Loc.T("…") : s; }

        return tool switch
        {
            "Read" or "NotebookRead" => (CatRead, Rel(Arg("file_path") ?? Arg("notebook_path"))),
            "Bash" or "BashOutput" or "PowerShell" => (CatBash, "$ " + Cut(Arg("command") ?? Arg("bash_id") ?? Loc.T("command"), 70)),
            "Grep" => (CatSearch, Loc.T("Grep ") + Cut(Arg("pattern") ?? "", 50)),
            "Glob" => (CatSearch, Loc.T("Glob ") + Cut(Arg("pattern") ?? "", 50)),
            "LS" => (CatSearch, Loc.T("Folder ") + Rel(Arg("path"))),
            "WebFetch" => (CatWeb, Cut(Arg("url") ?? Loc.T("page"), 70)),
            "WebSearch" => (CatWeb, Loc.T("Search: ") + Cut(Arg("query") ?? "", 60)),
            "Task" or "Agent" => (CatAgents, Loc.T("Subagent: ") + Cut(Arg("description") ?? Arg("subagent_type") ?? "", 60)),
            "Write" or "Edit" or "MultiEdit" or "NotebookEdit" => (CatWrites, Rel(Arg("file_path") ?? Arg("notebook_path"))),
            _ when tool.StartsWith("mcp__", StringComparison.Ordinal) => (CatMcp, string.Join(" · ", tool.Split("__").Skip(1))),
            _ => (CatOther, tool),
        };
    }

    /// <summary>Characters of text and images (in tokens) in a tool's response.</summary>
    private static (long Chars, long ImageTokens) ResultSize(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var c)) return (0, 0);
        if (c.ValueKind == JsonValueKind.String) return (c.GetString()?.Length ?? 0, 0);
        if (c.ValueKind != JsonValueKind.Array) return (0, 0);
        long chars = 0, images = 0;
        foreach (var part in c.EnumerateArray())
        {
            var t = Str(part, "type");
            if (t == "text") chars += Str(part, "text")?.Length ?? 0;
            else if (t == "image") images += ImageTokens(part);
        }
        return (chars, images);
    }

    /// <summary>
    /// Tokens in an image: width × height / 750 (how Claude counts them, up to ~1600 for a big image).
    /// The size is read from the PNG header; if that fails, 1600.
    /// </summary>
    private static long ImageTokens(JsonElement image)
    {
        try
        {
            if (image.TryGetProperty("source", out var src) && Str(src, "data") is { Length: > 64 } data)
            {
                var head = Convert.FromBase64String(data[..44]); // 33 bytes: firma + IHDR
                if (head.Length >= 24 && head[1] == 'P' && head[2] == 'N' && head[3] == 'G')
                {
                    long w = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(16)), h = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(20));
                    // Claude downsizes images to ~1.15 megapixels at most.
                    double scale = Math.Min(1, Math.Sqrt(1_150_000.0 / Math.Max(1, w * h)));
                    return Math.Max(50, (long)(w * scale * h * scale / 750));
                }
            }
        }
        catch (FormatException) { }
        return 1600;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    // ───── What BooSight spends in a session (its tools and what it adds to your messages) ─────

    /// <summary>
    /// How much of the session is BooSight's: calls to each tool (including subagents', which Claude Code saves
    /// in «session/subagents/*.jsonl»), what the AI writes into them, what they return, the screenshots and the text
    /// BooSight adds to your messages. Read-only.
    /// </summary>
    public static BooSightSpend? AnalyzeBooSight(string file)
    {
        try
        {
            var stats = new Dictionary<string, BooToolStat>(StringComparer.Ordinal);
            var ids = new Dictionary<string, string>(StringComparer.Ordinal); // tool_use_id → herramienta
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int addedMessages = 0;
            long addedChars = 0;
            const string prefix = "mcp__" + Services.AgentInstructions.ServerName + "__";

            void Scan(string path, bool subagent)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (reader.ReadLine() is { } line)
                {
                    if (!line.Contains(prefix, StringComparison.Ordinal) && !line.Contains("tool_result", StringComparison.Ordinal)
                        && !line.Contains("[BooSight", StringComparison.Ordinal)) continue; // almost all: fast
                    JsonDocument doc;
                    try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
                    using (doc)
                    {
                        var r = doc.RootElement;
                        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) continue;
                        var type = Str(r, "type");
                        bool side = subagent || (r.TryGetProperty("isSidechain", out var sc) && sc.ValueKind == JsonValueKind.True);
                        if (!msg.TryGetProperty("content", out var content)) continue;
                        if (type == "user" && !side && content.ValueKind == JsonValueKind.String) { Added(content.GetString()); continue; }
                        if (content.ValueKind != JsonValueKind.Array) continue;
                        foreach (var block in content.EnumerateArray())
                        {
                            switch (Str(block, "type"))
                            {
                                case "tool_use" when type == "assistant" && Str(block, "name") is { } name && name.StartsWith(prefix, StringComparison.Ordinal)
                                                    && Str(block, "id") is { } id && seen.Add(id):
                                {
                                    var tool = name[prefix.Length..];
                                    ids[id] = tool;
                                    var st = stats.TryGetValue(tool, out var old) ? old : new BooToolStat(tool, 0, 0, 0, 0, 0);
                                    long input = block.TryGetProperty("input", out var inp) ? inp.GetRawText().Length : 0;
                                    stats[tool] = st with { Calls = st.Calls + 1, SubagentCalls = st.SubagentCalls + (side ? 1 : 0), InputChars = st.InputChars + input };
                                    break;
                                }
                                case "tool_result" when Str(block, "tool_use_id") is { } rid && ids.TryGetValue(rid, out var t) && seen.Add("r" + rid):
                                {
                                    var (chars, imageTokens) = ResultSize(block);
                                    var st = stats[t];
                                    stats[t] = st with { OutputChars = st.OutputChars + chars, ImageTokens = st.ImageTokens + imageTokens };
                                    break;
                                }
                                case "text" when type == "user" && !side:
                                    Added(Str(block, "text"));
                                    break;
                            }
                        }
                    }
                }
            }

            void Added(string? text)
            {
                if (text is null) return;
                int at = text.IndexOf("[BooSight ·", StringComparison.Ordinal);
                if (at < 0) return;
                addedMessages++;
                addedChars += text.Length - at;
            }

            Scan(file, subagent: false);
            var subDir = Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileNameWithoutExtension(file), "subagents");
            if (Directory.Exists(subDir))
                foreach (var f in Directory.EnumerateFiles(subDir, "*.jsonl")) Scan(f, subagent: true);
            return new BooSightSpend([.. stats.Values.OrderByDescending(x => x.InputChars + x.OutputChars + x.ImageTokens * 4)], addedMessages, addedChars);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>One BooSight tool in a session: calls (of which, in subagents), what the AI wrote, what came back and the images.</summary>
public sealed record BooToolStat(string Tool, int Calls, int SubagentCalls, long InputChars, long OutputChars, long ImageTokens)
{
    /// <summary>Approximate tokens (≈ 3.5 characters per token; images, by their size).</summary>
    public long Tokens => (long)((InputChars + OutputChars) / 3.5) + ImageTokens;
}

public sealed record BooSightSpend(IReadOnlyList<BooToolStat> Tools, int AddedMessages, long AddedChars)
{
    public long AddedTokens => (long)(AddedChars / 3.5);
    public long TotalTokens => Tools.Sum(t => t.Tokens) + AddedTokens;
}
