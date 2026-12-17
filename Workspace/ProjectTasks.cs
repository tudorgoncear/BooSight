using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Boo.Workspace;

/// <summary>A pending task found in the code (TODO, FIXME, HACK or XXX inside a comment).</summary>
public sealed record TodoHit(string FullPath, string RelPath, int Line, string Tag, string Text, string FullText)
{
    public string FileName => Path.GetFileName(RelPath);
    public string Folder => Path.GetDirectoryName(RelPath) is { Length: > 0 } d ? d + Path.DirectorySeparatorChar : "";
    public string LineText => Loc.F("  ·  line {0}", Line);
    public string Location => $"{RelPath}:{Line}";
    public bool IsFixme => Tag is "FIXME" or "XXX";
}

/// <summary>Searches the project's code for TODO, FIXME, HACK and XXX in comments.</summary>
public static partial class CodeTodoScanner
{
    /// <summary>Known code extensions and their language (Statistics uses it too).</summary>
    public static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "C#", [".razor"] = Loc.T("Razor"), [".cshtml"] = Loc.T("Razor"), [".xaml"] = "XAML", [".ts"] = "TypeScript", [".tsx"] = "TypeScript",
        [".js"] = "JavaScript", [".jsx"] = "JavaScript", [".mjs"] = "JavaScript", [".py"] = Loc.T("Python"), [".java"] = Loc.T("Java"), [".kt"] = Loc.T("Kotlin"),
        [".rs"] = Loc.T("Rust"), [".go"] = Loc.T("Go"), [".c"] = "C", [".h"] = Loc.T("C/C++ (headers)"), [".cpp"] = "C++", [".hpp"] = "C++", [".cc"] = "C++",
        [".php"] = "PHP", [".rb"] = Loc.T("Ruby"), [".swift"] = Loc.T("Swift"), [".sql"] = "SQL", [".html"] = "HTML", [".css"] = "CSS", [".scss"] = "SCSS",
        [".json"] = "JSON", [".xml"] = "XML", [".yml"] = "YAML", [".yaml"] = "YAML", [".md"] = Loc.T("Markdown"), [".ps1"] = "PowerShell",
        [".sh"] = Loc.T("Shell"), [".csproj"] = Loc.T(".NET projects"), [".slnx"] = Loc.T(".NET solutions"), [".sln"] = Loc.T(".NET solutions"), [".vue"] = Loc.T("Vue"),
        [".svelte"] = Loc.T("Svelte"), [".dart"] = Loc.T("Dart"), [".lua"] = Loc.T("Lua"), [".toml"] = "TOML",
    };

    /// <summary>
    /// Only real marks: uppercase and right after a comment starts (//, #, /*, * , &lt;!--, @*, --),
    /// so phrases like «todo el grupo» or the word in the middle of a text don't show up.
    /// </summary>
    [GeneratedRegex(@"(?://+|#+|/\*+|^\s*\*+|<!--|@\*|^\s*--)\s*\[?\s*(TODO|FIXME|HACK|XXX)\b\s*(?:\([^)]*\))?\]?\s*[:\-–—]?\s*(.*)")]
    private static partial Regex TodoPattern();

    private const int MaxLineLength = 400;   // longer: minified code or data, not someone's comment
    public const int MaxTodos = 300;

    /// <summary>Is it inside a hidden folder (.git, .claude, .github…)? Those belong to tools, not your code.</summary>
    public static bool InHiddenFolder(string root, string file)
    {
        var parts = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (int i = 0; i < parts.Length - 1; i++)
            if (parts[i].StartsWith('.')) return true;
        return false;
    }

    private static string Clean(string text)
    {
        text = text.Trim();
        foreach (var tail in new[] { "*/", "-->", "*@" })
            if (text.EndsWith(tail, StringComparison.Ordinal)) text = text[..^tail.Length].TrimEnd();
        return text;
    }

    /// <summary>The code's tasks (at most <see cref="MaxTodos"/>), FIXME/XXX first, and how many there are in total.</summary>
    public static (List<TodoHit> Hits, int Total) Scan(string root, CancellationToken ct = default)
    {
        var list = new List<TodoHit>();
        int found = 0;
        foreach (var f in ProjectFiles.Enumerate(root))
        {
            ct.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(f);
            if (!Languages.ContainsKey(ext) || ext is ".json" or ".md" || InHiddenFolder(root, f)
                || f.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (new FileInfo(f).Length > 3_000_000) continue;
                int n = 0;
                foreach (var line in File.ReadLines(f))
                {
                    n++;
                    if (line.Length > MaxLineLength) continue;
                    if (TodoPattern().Match(line) is not { Success: true } m) continue;
                    if (++found > MaxTodos) continue;
                    var full = Clean(m.Groups[2].Value);
                    if (full.Length == 0) full = Loc.T("(no description)");
                    var shown = full.Length > 160 ? full[..157].TrimEnd() + Loc.T("…") : full;
                    list.Add(new TodoHit(f, Path.GetRelativePath(root, f), n, m.Groups[1].Value, shown, full));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var ordered = list.OrderBy(h => h.IsFixme ? 0 : h.Tag == "TODO" ? 1 : 2)
                          .ThenBy(h => h.RelPath, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Line).ToList();
        return (ordered, found);
    }
}

/// <summary>A task you wrote down, optionally linked to a file and a line.</summary>
public sealed partial class ManualTask : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public DateTime Created { get; init; } = DateTime.Now;
    [ObservableProperty] public partial string Text { get; set; } = "";
    [ObservableProperty] public partial bool Done { get; set; }
    /// <summary>Path relative to the project folder (null if not linked to any file).</summary>
    public string? File { get; init; }
    public int? Line { get; init; }

    // When the AI ticks it off: who, when, with which message of yours and in which conversation.
    [ObservableProperty] public partial string? ClosedBy { get; set; }
    [ObservableProperty] public partial DateTime? ClosedAt { get; set; }
    [ObservableProperty] public partial string? ClosedPrompt { get; set; }
    [ObservableProperty] public partial string? ClosedConversation { get; set; }
    /// <summary>What the AI said it did (one sentence), if it said.</summary>
    [ObservableProperty] public partial string? ClosedNote { get; set; }

    public bool IsAutoClosed => Done && ClosedPrompt is not null;

    public string ClosedText
    {
        get
        {
            if (ClosedAt is not { } at) return "";
            var when = at.Date == DateTime.Today ? Loc.F("today {0:HH:mm}", at)
                     : at.Date == DateTime.Today.AddDays(-1) ? Loc.F("yesterday {0:HH:mm}", at) : at.ToString(Loc.T("MM/dd HH:mm"));
            return Loc.F("Ticked off by {0} · {1}", ClosedBy ?? Loc.T("the AI"), when);
        }
    }

    /// <summary>Your message that closed it, trimmed.</summary>
    public string PromptPreview => ClosedPrompt is null ? "" : Loc.T("“") + (ClosedPrompt.Length > 160 ? ClosedPrompt[..157].TrimEnd() + Loc.T("…") : ClosedPrompt) + Loc.T("”");

    partial void OnDoneChanged(bool value) => OnPropertyChanged(nameof(IsAutoClosed));
    partial void OnClosedPromptChanged(string? value)
    {
        OnPropertyChanged(nameof(IsAutoClosed));
        OnPropertyChanged(nameof(PromptPreview));
    }
    partial void OnClosedAtChanged(DateTime? value) => OnPropertyChanged(nameof(ClosedText));
    partial void OnClosedByChanged(string? value) => OnPropertyChanged(nameof(ClosedText));

    public bool HasLocation => File is not null;
    public string LocationText => File is null ? "" : Line is { } l ? Loc.F("{0}  ·  line {1}", Path.GetFileName(File), l) : Path.GetFileName(File);
    public string LocationTip => File is null ? "" : Line is { } l ? Loc.F("Open {0} at line {1}", File, l) : Loc.F("Open {0}", File);
}

/// <summary>Your tasks for each project, in %LocalAppData%\BooSight\tasks\ (not mixed with the code and not in git).</summary>
public static class TaskStore
{
    private sealed record Saved(string Id, string Text, bool Done, DateTime Created, string? File, int? Line,
        string? ClosedBy = null, DateTime? ClosedAt = null, string? ClosedPrompt = null, string? ClosedConversation = null, string? ClosedNote = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string FileFor(string root)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\').ToLowerInvariant())));
        return global::Boo.Services.AppPaths.In("tasks",
            $"{new DirectoryInfo(root).Name}-{hash[..12]}.json");
    }

    public static List<ManualTask> Load(string root)
    {
        try
        {
            var file = FileFor(root);
            if (!System.IO.File.Exists(file)) return [];
            var saved = JsonSerializer.Deserialize<List<Saved>>(System.IO.File.ReadAllText(file), Json) ?? [];
            return saved.Where(s => !string.IsNullOrWhiteSpace(s.Text))
                        .Select(s => new ManualTask
                        {
                            Id = s.Id, Text = s.Text, Done = s.Done, Created = s.Created, File = s.File, Line = s.Line,
                            ClosedBy = s.ClosedBy, ClosedAt = s.ClosedAt, ClosedPrompt = s.ClosedPrompt,
                            ClosedConversation = s.ClosedConversation, ClosedNote = s.ClosedNote,
                        })
                        .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static void Save(string root, IEnumerable<ManualTask> tasks)
    {
        try
        {
            var file = FileFor(root);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var data = tasks.Select(t => new Saved(t.Id, t.Text, t.Done, t.Created, t.File, t.Line,
                t.ClosedBy, t.ClosedAt, t.ClosedPrompt, t.ClosedConversation, t.ClosedNote)).ToList();
            System.IO.File.WriteAllText(file, JsonSerializer.Serialize(data, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
