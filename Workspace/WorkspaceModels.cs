using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Boo.Ai;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;

namespace Boo.Workspace;

/// <summary>Which icon a file gets in the tree and in tabs (a small Lucide-style icon set).</summary>
public static class FileIcons
{
    private static readonly HashSet<string> Code = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".vb", ".fs", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".py", ".ps1", ".psm1", ".sh", ".bat", ".cmd", ".sql",
        ".css", ".scss", ".less", ".html", ".htm", ".razor", ".cshtml", ".vue", ".svelte", ".xaml", ".xml", ".java", ".kt",
        ".go", ".rs", ".c", ".h", ".cpp", ".hpp", ".php", ".rb", ".swift", ".csproj", ".sln", ".slnx", ".fsproj", ".vbproj",
    };
    private static readonly HashSet<string> Data = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".yaml", ".yml", ".toml", ".ini", ".config", ".props", ".targets", ".resx", ".env", ".editorconfig",
        ".gitignore", ".gitattributes", ".lock",
    };
    private static readonly HashSet<string> Text = new(StringComparer.OrdinalIgnoreCase) { ".md", ".txt", ".log", ".rst", ".csv" };
    private static readonly HashSet<string> Image = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".bmp", ".webp" };

    /// <summary>Icon colour by file type (key of <see cref="Themes.ThemeManager.TintBrush"/>), or null.</summary>
    public static string? TintFor(string path)
    {
        var name = Path.GetFileName(path);
        if (name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".dockerignore", StringComparison.OrdinalIgnoreCase)) return "docker";
        if (name.StartsWith(".git", StringComparison.OrdinalIgnoreCase)) return "git";
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" or ".csx" => "csharp",
            ".razor" or ".cshtml" => "razor",
            ".ts" or ".tsx" => "ts",
            ".js" or ".jsx" or ".mjs" or ".cjs" => "js",
            ".html" or ".htm" or ".vue" or ".svelte" => "web",
            ".css" or ".scss" or ".less" => "style",
            ".py" => "py",
            ".json" or ".jsonc" or ".toml" or ".ini" or ".config" or ".env" or ".lock" or ".resx" => "data",
            ".yml" or ".yaml" => "yaml",
            ".md" or ".txt" or ".rst" => "md",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".svg" or ".ico" or ".bmp" or ".webp" => "image",
            ".ps1" or ".psm1" or ".sh" or ".bat" or ".cmd" => "shell",
            ".csproj" or ".sln" or ".slnx" or ".fsproj" or ".vbproj" or ".props" or ".targets" or ".xaml" or ".xml" => "project",
            ".sql" => "sql",
            ".fs" or ".fsx" => "fsharp",
            ".vb" => "vb",
            ".go" => "go",
            ".rs" => "rust",
            ".java" => "java",
            ".kt" or ".kts" => "kotlin",
            ".php" => "php",
            ".rb" => "ruby",
            ".dart" => "dart",
            ".swift" => "swift",
            ".ex" or ".exs" => "elixir",
            ".c" or ".h" or ".cpp" or ".cc" or ".hpp" => "cpp",
            _ => null,
        };
    }

    /// <summary>
    /// A language's files carry its short name inside the icon, like project folders: «C#», «TS», «Py»…
    /// (null: its type's normal icon).
    /// </summary>
    public static string? AbbrFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" or ".csx" => "C#",
        ".fs" or ".fsx" => "F#",
        ".vb" => "VB",
        ".ts" or ".mts" or ".cts" => "TS",
        ".tsx" => "TSX",
        ".js" or ".mjs" or ".cjs" => "JS",
        ".jsx" => "JSX",
        ".py" => "Py",
        ".go" => "Go",
        ".rs" => "Rs",
        ".java" => "Jv",
        ".kt" or ".kts" => "Kt",
        ".php" => "Ph",
        ".rb" => "Rb",
        ".dart" => "Dt",
        ".swift" => "Sw",
        ".ex" or ".exs" => "Ex",
        ".c" => "C",
        ".h" => "H",
        ".cpp" or ".cc" => "C++",
        ".hpp" => "H++",
        ".ps1" or ".psm1" => "PS",
        ".sql" => "SQL",
        ".razor" or ".cshtml" => "@",
        _ => null,
    };

    /// <summary>"code", "data", "text", "image" o "file".</summary>
    public static string KindFor(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Length == 0) ext = Path.GetFileName(path); // .gitignore, .editorconfig…
        return Code.Contains(ext) ? "code" : Data.Contains(ext) ? "data" : Text.Contains(ext) ? "text" : Image.Contains(ext) ? "image" : "file";
    }
}

/// <summary>File tree node. Folders load their children when expanded.</summary>
public sealed partial class FileNode : ObservableObject
{
    private static readonly FileNode Placeholder = new(Loc.T("…"), "", false);
    private bool _loaded;

    public FileNode(string name, string fullPath, bool isDirectory)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        if (isDirectory) Children.Add(Placeholder);
        if (isDirectory && !string.IsNullOrEmpty(fullPath)) DetectKind();
        FileAbbr = isDirectory ? null : FileIcons.AbbrFor(name);
    }

    /// <summary>If the folder is a project (C#, Rust, Go…): marked in the tree with its language.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IconTint), nameof(HasIconTint), nameof(KindTint), nameof(KindTip), nameof(IsProject),
        nameof(HasFramework), nameof(FrameworkTint), nameof(HasFrameworkTint))]
    public partial Services.ProjectKind? Kind { get; set; }
    /// <summary>Its icon is the language's (a filled folder with «C#», «TS», «Go»…).</summary>
    public bool IsProject => Kind is not null;
    public System.Windows.Media.Brush? KindTint => Themes.ThemeManager.TintBrush(Kind?.Tint);
    public string? KindTip => Kind is null ? null
        : Kind.Framework is { } fw ? Loc.F("{0} project · {1} ({2})", Kind.Name, fw, Kind.Marker)
        : Loc.F("{0} project ({1})", Kind.Name, Kind.Marker);
    /// <summary>Next to the name: React, Angular, ASP.NET Core, FastAPI… (if known).</summary>
    public bool HasFramework => Kind?.Framework is not null;
    public System.Windows.Media.Brush? FrameworkTint => Themes.ThemeManager.TintBrush(Kind?.FrameworkTint);
    public bool HasFrameworkTint => FrameworkTint is not null;

    /// <summary>«Template for .cs files…» (right click on a file with an extension).</summary>
    public string? TemplateExt => IsDirectory || IsPending ? null : Path.GetExtension(Name) is { Length: > 1 } e ? e.ToLowerInvariant() : null;
    public string? TemplateLabel => TemplateExt is { } e ? Loc.F("Template for {0} files…", e) : null;
    public bool HasTemplate => TemplateExt is not null;

    /// <summary>«C#», «TS»… inside a code file's icon.</summary>
    public string? FileAbbr { get; }
    public bool HasFileAbbr => FileAbbr is not null;

    /// <summary>
    /// Checked separately (reading the folder mustn't slow the tree): whether it's a project and whether it's empty. An empty folder
    /// gets no expand arrow (there's nothing inside).
    /// </summary>
    private void DetectKind()
    {
        var dir = FullPath;
        var ui = System.Windows.Application.Current?.Dispatcher;
        if (ui is null) return;
        Task.Run(() =>
        {
            bool empty;
            try { empty = !Directory.EnumerateFileSystemEntries(dir).Any(e => !ProjectFiles.IgnoredDirs.Contains(Path.GetFileName(e)) || File.Exists(e)); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { empty = false; }
            var kind = empty ? null : Services.ProjectKinds.Detect(dir);
            if (kind is null && !empty) return;
            ui.BeginInvoke(() =>
            {
                if (FullPath != dir) return;
                if (kind is not null) Kind = kind;
                if (empty && !_loaded && Children.Count == 1 && Children[0] == Placeholder) Children.Clear();
            });
        });
    }

    /// <summary>
    /// A folder in a search's result tree: already expanded and only with what matches
    /// (the rest of the files aren't read from disk). The name may join several folders: «src / Api / Endpoints».
    /// </summary>
    public static FileNode SearchFolder(string name, string fullPath, string? tint = null, bool isRoot = false)
    {
        var node = new FileNode(name, fullPath, true) { _loaded = true, ProjectTint = tint, IsWorkspaceRoot = isRoot };
        node.Children.Clear();
        node.IsExpanded = true;
        return node;
    }

    public string Name { get; private set; }
    public string FullPath { get; private set; }
    private List<string>? _mergedParts;

    /// <summary>What shows on hover: the name, or the whole path if several folders are joined.</summary>
    public string Tip => IsWorkspaceRoot ? FullPath : _mergedParts is null ? Name : string.Join(" / ", _mergedParts);
    public bool IsDirectory { get; }
    /// <summary>With several folders in the project, each one is a tree root (the main one and the added ones).</summary>
    public bool IsWorkspaceRoot { get; init; }
    /// <summary>An added folder (not the main one): it can be removed from the project.</summary>
    public bool IsExtraRoot { get; init; }

    /// <summary>Joins this folder with its only subfolder (for search results): «src» + «Api» → «src / Api».</summary>
    public void MergeWithOnlyChild()
    {
        var child = Children[0];
        _mergedParts ??= [Name];
        _mergedParts.AddRange(child._mergedParts ?? [child.Name]);
        // If long, shorten it in the middle: you see where it starts and which folder it ends in («.deps / … / Vault.Api / Endpoints»).
        Name = _mergedParts.Count > 3 && string.Join(" / ", _mergedParts).Length > 26
            ? Loc.F("{0} / … / {1} / {2}", _mergedParts[0], _mergedParts[^2], _mergedParts[^1])
            : string.Join(" / ", _mergedParts);
        FullPath = child.FullPath;
        Children.Clear();
        foreach (var c in child.Children) Children.Add(c);
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FullPath));
        OnPropertyChanged(nameof(Tip));
    }
    /// <summary>Icon: "folder" or the file type (<see cref="FileIcons.KindFor"/>).</summary>
    public string IconKind => IsDirectory ? "folder" : FileIcons.KindFor(Name);

    /// <summary>In a workspace, the colour of the project it belongs to (its folders and root carry it). Children inherit it.</summary>
    public string? ProjectTint { get; init; }
    /// <summary>Icon colour: folders, their project's; files, their type's.</summary>
    public System.Windows.Media.Brush? IconTint => Themes.ThemeManager.TintBrush(IsDirectory ? Kind?.Tint ?? ProjectTint : FileIcons.TintFor(Name));
    public bool HasIconTint => IconTint is not null;
    /// <summary>The root of a workspace project: its name and its guide, in its colour.</summary>
    public System.Windows.Media.Brush? RootTint => IsWorkspaceRoot ? Themes.ThemeManager.TintBrush(ProjectTint) : null;
    public bool HasRootTint => RootTint is not null;
    public ObservableCollection<FileNode> Children { get; } = [];
    /// <summary>What screen readers read in the tree.</summary>
    public override string ToString() => Name;

    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsSelected { get; set; }

    // ───── Create and rename in the tree itself ─────

    /// <summary>Its name is being typed (rename, or a new one's slot).</summary>
    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string? EditText { get; set; }
    /// <summary>Why the typed name isn't valid (shown under the field).</summary>
    [ObservableProperty] public partial string? EditError { get; set; }
    /// <summary>The slot for a file or folder that doesn't exist yet: <see cref="FullPath"/> is the folder where it will be created.</summary>
    public bool IsPending { get; private init; }
    /// <summary>The extension suggested when creating the file (already typed; can be changed or deleted).</summary>
    public string? SuggestedExt { get; set; }
    /// <summary>Workspace roots and joined search names can't be renamed from here.</summary>
    public bool CanRename => !IsWorkspaceRoot && _mergedParts is null && !IsPending && !string.IsNullOrEmpty(FullPath);

    public static FileNode Pending(string folder, bool directory)
    {
        var n = new FileNode("", folder, directory) { IsPending = true, _loaded = true };
        n.Children.Clear();
        n.EditText = "";
        n.IsEditing = true;
        return n;
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !_loaded) Load();
    }

    public void Load()
    {
        // A file's children were already grouped when its folder was read.
        if (!IsDirectory) return;
        _loaded = true;
        Children.Clear();
        foreach (var n in ReadChildren(FullPath, ProjectTint)) Children.Add(n);
    }

    public static IEnumerable<FileNode> ReadChildren(string dir, string? tint = null)
    {
        string[] dirs, files;
        try { dirs = Directory.GetDirectories(dir); files = Directory.GetFiles(dir); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { yield break; }

        foreach (var d in dirs.Where(d => !ProjectFiles.IgnoredDirs.Contains(Path.GetFileName(d))).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            yield return new FileNode(Path.GetFileName(d), d, true) { ProjectTint = tint };
        // Like in Visual Studio: Counter.razor.cs and Counter.razor.css go inside Counter.razor; MainWindow.xaml.cs,
        // inside MainWindow.xaml; appsettings.Development.json, inside appsettings.json.
        var names = files.Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nodes = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase);
        var nested = new List<(string Parent, FileNode Node)>();
        foreach (var f in files.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(f);
            var node = new FileNode(name, f, false) { ProjectTint = tint };
            if (NestParent(name, names) is { } parent) nested.Add((parent, node));
            else nodes[name] = node;
        }
        foreach (var (parent, node) in nested)
            if (nodes.TryGetValue(parent, out var p)) p.Children.Add(node);
            else nodes[node.Name] = node;
        foreach (var n in nodes.Values.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)) yield return n;
    }

    private static readonly string[] NestingHosts = [".razor", ".cshtml", ".xaml", ".axaml"];

    /// <summary>The file <paramref name="name"/> nests under in the tree (null: it stands alone).</summary>
    public static string? NestParent(string name, ICollection<string> siblings)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var host = Path.GetFileNameWithoutExtension(name);
        if (ext is ".cs" or ".css" or ".js" or ".scss" or ".less" or ".vb" or ".fs"
            && NestingHosts.Any(h => host.EndsWith(h, StringComparison.OrdinalIgnoreCase)) && siblings.Contains(host)) return host;
        // appsettings.Development.json → appsettings.json
        if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase) && host.Contains('.'))
        {
            var parent = host[..host.IndexOf('.')] + ext;
            if (!parent.Equals(name, StringComparison.OrdinalIgnoreCase) && siblings.Contains(parent)
                && parent.StartsWith("appsettings", StringComparison.OrdinalIgnoreCase)) return parent;
        }
        return null;
    }

    /// <summary>Is it a file «attached» to another (Counter.razor.cs to Counter.razor)? Renaming one renames them together.</summary>
    public static bool IsCompanionOf(string path, string hostPath) =>
        path.StartsWith(hostPath + ".", StringComparison.OrdinalIgnoreCase)
        && NestingHosts.Any(h => hostPath.EndsWith(h, StringComparison.OrdinalIgnoreCase))
        && Path.GetDirectoryName(path) == Path.GetDirectoryName(hostPath)
        && Path.GetFileName(path)[(Path.GetFileName(hostPath).Length + 1)..] is "cs" or "css" or "js" or "scss" or "less" or "vb" or "fs";
}

/// <summary>An editor tab: an open file or the diff of an AI change.</summary>
public sealed partial class EditorDocument : ObservableObject
{
    private Encoding _encoding = new UTF8Encoding(false);
    private DateTime _loadedWriteTime;
    private byte[]? _loadedHash;
    private bool _suppressDirty;

    private EditorDocument(string fullPath, string relPath)
    {
        FullPath = fullPath;
        RelPath = relPath;
    }

    public string FullPath { get; }
    public string RelPath { get; }
    public string FileName => Path.GetFileName(FullPath);
    public bool IsDiff => Diff is not null;
    /// <summary>The file name; the tab's icon says it's a diff.</summary>
    public string Title => FileName;
    public string IconKind => IsDiff ? "diff" : FileIcons.KindFor(FullPath);
    /// <summary>«C#», «TS»… inside the tab's icon (like in the tree).</summary>
    public string? FileAbbr => IsDiff ? null : FileIcons.AbbrFor(FullPath);
    public bool HasFileAbbr => FileAbbr is not null;
    public System.Windows.Media.Brush? IconTint => IsDiff ? null : Themes.ThemeManager.TintBrush(FileIcons.TintFor(FullPath));
    public bool HasIconTint => IconTint is not null;

    /// <summary>In a workspace: which project it belongs to (name and its colour, the same as in the tree).</summary>
    [ObservableProperty] public partial string? Project { get; set; }
    [ObservableProperty] public partial System.Windows.Media.Brush? ProjectBrush { get; set; }
    /// <summary>If another tab has the same name, what tells them apart: «Shop_OrdersService» or «Shop.OrdersService.API».</summary>
    [ObservableProperty] public partial string? Hint { get; set; }
    /// <summary>«Shop_OrdersService › Shop.OrdersService.API/Program.cs» (or the relative path outside a workspace).</summary>
    [ObservableProperty] public partial string? DisplayPath { get; set; }
    public string TabTip => DisplayPath ?? RelPath;
    partial void OnDisplayPathChanged(string? value) => OnPropertyChanged(nameof(TabTip));
    /// <summary>What screen readers read in tabs.</summary>
    public override string ToString() => IsDiff ? Loc.F("Changes in {0}", FileName) : FileName;

    public TextDocument? Document { get; private set; }
    public IHighlightingDefinition? Highlighting { get; private set; }

    /// <summary>Requests the syntax colours again (on theme change).</summary>
    public void RefreshHighlighting()
    {
        if (IsDiff) return;
        Highlighting = DarkHighlighting.ForFile(FullPath);
        OnPropertyChanged(nameof(Highlighting));
    }
    public IReadOnlyList<DiffLine>? Diff { get; private set; }
    public string? DiffSummary { get; private set; }

    [ObservableProperty] public partial bool IsDirty { get; set; }

    /// <summary>
    /// What to compare with to mark changes in the editor (green for new, red for deleted):
    /// how it was before the AI changed it or, if unknown, at git's last commit. Null = no marks.
    /// </summary>
    [ObservableProperty] public partial string? Baseline { get; set; }

    /// <summary>
    /// How the AI left the file (with an AI turn's base). With it only what the AI did and is still there is marked:
    /// what you type isn't painted. Null with git's base.
    /// </summary>
    [ObservableProperty] public partial string? BaselineAfter { get; set; }

    /// <summary>
    /// Preview tab (italic title), like in VS Code: opening another file in passing replaces it. It becomes fixed
    /// when you type in it, save, double click or use «Keep open».
    /// </summary>
    [ObservableProperty] public partial bool IsPreview { get; set; }

    partial void OnIsDirtyChanged(bool value) { if (value) IsPreview = false; }

    /// <summary>
    /// Pinned: goes on the left with a pin, isn't closed by «Close others / all / saved» or the middle click,
    /// and is remembered when reopening the project.
    /// </summary>
    [ObservableProperty] public partial bool IsPinned { get; set; }
    /// <summary>It's in one of the side editors: it doesn't show among the main one's tabs.</summary>
    [ObservableProperty] public partial bool IsInPane { get; set; }

    partial void OnIsPinnedChanged(bool value) { if (value) IsPreview = false; }

    /// <summary>Where the cursor and scroll were when leaving the tab (to return to the same spot).</summary>
    public int CaretOffset { get; set; }
    public double ScrollY { get; set; }

    /// <summary>Which turn the marks are from (for «Seen»).</summary>
    public string? MarksKey { get; set; }

    /// <summary>What the marks are relative to («before the AI», «last commit»), for the status bar.</summary>
    [ObservableProperty] public partial string? BaselineLabel { get; set; }

    public static EditorDocument OpenFile(string root, string fullPath)
    {
        var doc = new EditorDocument(fullPath, Path.GetRelativePath(root, fullPath))
        {
            Highlighting = DarkHighlighting.ForFile(fullPath),
            Document = new TextDocument(),
        };
        doc.Document.TextChanged += (_, _) => { if (!doc._suppressDirty) doc.IsDirty = true; };
        doc.Reload();
        return doc;
    }

    public static EditorDocument OpenDiff(FileChange change) =>
        OpenDiffText(change.FullPath, change.RelPath, change.BeforeText, change.AfterText, $"{change.RelPath} · {change.Summary}");

    /// <summary>Change view between two texts: by default the whole file, with deletions in red and additions in green.</summary>
    public static EditorDocument OpenDiffText(string fullPath, string relPath, string before, string after, string summary)
    {
        var doc = new EditorDocument(fullPath, relPath) { _before = before, _after = after, DiffSummary = summary };
        doc.RebuildDiff();
        return doc;
    }

    private string _before = "", _after = "";

    /// <summary>Whole file (true) or only the changed chunks (false).</summary>
    [ObservableProperty] public partial bool ShowWholeFile { get; set; } = true;

    partial void OnShowWholeFileChanged(bool value) => RebuildDiff();

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void ToggleWholeFile() => ShowWholeFile = !ShowWholeFile;

    /// <summary>Position of the first changed line in Diff (to open the view there).</summary>
    public int FirstChange { get; private set; }

    private void RebuildDiff()
    {
        Diff = Checkpoint.Diff(_before, _after, ShowWholeFile ? -1 : 3);
        FirstChange = Math.Max(0, Diff.ToList().FindIndex(l => l.Kind is DiffLineKind.Added or DiffLineKind.Removed));
        OnPropertyChanged(nameof(Diff));
    }

    public void Reload()
    {
        if (Document is null) return;
        // With whatever encoding it has (UTF-8, with or without BOM, UTF-16 or Windows-1252): saving writes it the same.
        var bytes = File.ReadAllBytes(FullPath);
        var text = Checkpoint.Decode(bytes, out var encoding);
        _loadedHash = System.Security.Cryptography.SHA256.HashData(bytes);
        _encoding = encoding;
        _suppressDirty = true;
        try
        {
            Document.Text = text;
            Document.UndoStack.ClearAll();
        }
        finally { _suppressDirty = false; }
        IsDirty = false;
        _loadedWriteTime = File.GetLastWriteTimeUtc(FullPath);
    }

    public bool Save(Func<bool, bool> confirmConflict)
    {
        if (Document is null) return true;
        byte[]? CurrentHash()
        {
            try
            {
                using var input = File.OpenRead(FullPath);
                return System.Security.Cryptography.SHA256.HashData(input);
            }
            catch (FileNotFoundException) { return null; }
        }

        // External tools sometimes keep the date when replacing a file.
        var disk = CurrentHash();
        var text = Document.Text;
        byte[] bytes = [.. _encoding.GetPreamble(), .. _encoding.GetBytes(text)];
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        if (!hash.AsSpan().SequenceEqual(disk))
        {
            if ((disk is null || !disk.AsSpan().SequenceEqual(_loadedHash)) && !confirmConflict(disk != null)) return false;
            using var output = new FileStream(FullPath, disk == null ? FileMode.CreateNew : FileMode.Open,
                FileAccess.ReadWrite, FileShare.Read);
            if (disk != null && !System.Security.Cryptography.SHA256.HashData(output).AsSpan().SequenceEqual(disk))
                throw new IOException(Loc.T("The file changed again while saving. Check the version on disk."));
            output.Position = 0;
            output.Write(bytes);
            output.SetLength(bytes.Length);
        }
        _loadedHash = hash;
        _loadedWriteTime = File.GetLastWriteTimeUtc(FullPath);
        IsDirty = Document.Text != text;
        return !IsDirty;
    }

    /// <summary>True if the file changed on disk since it was loaded (e.g. the AI edited it).</summary>
    public bool ChangedOnDisk => File.Exists(FullPath) && File.GetLastWriteTimeUtc(FullPath) != _loadedWriteTime;
}

public enum ChatRole { User, Assistant, Activity, Error, Info }

public sealed partial class ChatMessage(ChatRole role, string text) : ObservableObject
{
    public ChatRole Role { get; } = role;
    public long Turn { get; init; }
    public string? Agent { get; init; }
    [ObservableProperty] public partial string Text { get; set; } = text;

    /// <summary>A message of yours that is a command («/compact»…): shown as a command, not as text.</summary>
    public bool IsCommand => Role == ChatRole.User && Text.StartsWith('/');

    /// <summary>Attached images (paths in BooSight's attachments folder).</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>On an error: its one-click fix and the technical output folded below (see <see cref="Services.Trouble"/>).</summary>
    public Services.Trouble? Fix { get; init; }
}

/// <summary>Chat card: Claude asks for permission for something (a command…) and the user decides.</summary>
public sealed partial class PermissionCard(PermissionRequest request) : ObservableObject
{
    public PermissionRequest Request { get; } = request;
    public string Title => Request.Title;
    public string Subject => Request.Subject;
    public string? Description => Request.Description;
    public bool IsCommand => Request.ToolName is "Bash" or "PowerShell";

    [ObservableProperty] public partial bool IsPending { get; set; } = true;
    [ObservableProperty] public partial string? Result { get; set; }

    public void Resolve(PermissionDecision decision, string result)
    {
        if (!IsPending) return;
        IsPending = false;
        Result = result;
        Request.Decision.TrySetResult(decision);
    }
}

/// <summary>Chat card with the files the AI changed in a turn.</summary>
public sealed partial class ChangeSet : ObservableObject
{
    public ChangeSet(IEnumerable<FileChange> changes)
    {
        foreach (var c in changes) Changes.Add(new ChangeRow(c));
    }

    public ObservableCollection<ChangeRow> Changes { get; } = [];
    public string Title => Changes.Count == 1 ? Loc.T("1 file changed") : Loc.F("{0} files changed", Changes.Count);

    /// <summary>The same changes grouped by the decision that produced them (empty if the AI explained nothing in the turn).</summary>
    public ObservableCollection<DecisionGroup> Decisions { get; } = [];
    [ObservableProperty] public partial bool HasDecisions { get; set; }
    /// <summary>The AI's steps in this turn (each file it wrote), to go back to before any of them.</summary>
    public ObservableCollection<StepRow> Steps { get; } = [];
    [ObservableProperty] public partial bool HasSteps { get; set; }
    [ObservableProperty] public partial bool ShowSteps { get; set; }

    /// <summary>See the files one by one instead of by decision.</summary>
    [ObservableProperty] public partial bool ShowFiles { get; set; } = true;

    /// <summary>Where these changes are stored (to see them again when opening the conversation another day).</summary>
    public string? Id { get; init; }

    /// <summary>From a past conversation: they can be viewed but not undone (it would overwrite whatever was done since).</summary>
    public bool IsHistory { get; init; }
}

public sealed partial class ChangeRow(FileChange change) : ObservableObject
{
    public FileChange Change { get; } = change;
    [ObservableProperty] public partial bool IsReverted { get; set; }

    /// <summary>In a workspace: the project (with its colour) and the path inside it; outside, only the path.</summary>
    public string? Project { get; set; }
    public System.Windows.Media.Brush? ProjectBrush { get; set; }
    public string ProjectPrefix => Project is null ? "" : Project + "  ";
    public string? ShortPath { get; set; }
    public string PathText => (ShortPath ?? Change.RelPath).Replace('\\', '/');
}

/// <summary>A permission mode (Edit, Read only, Everything) with its icon for the button next to Send.</summary>
public sealed record PermissionOption(PermissionMode Mode, string Label, string Tooltip, string Icon);

/// <summary>
/// A message written while the AI was working: it waits in the queue and is sent only when the turn ends.
/// The editor context is taken when it's written (it's what you had in front of you at that moment).
/// </summary>
public sealed class QueuedMessage(string text, List<string> images, string prompt)
{
    public string Text { get; } = text;
    public List<string> Images { get; } = images;
    public string Prompt { get; } = prompt;

    /// <summary>Permissions just for this message (Tools that only look go as «Read only»). Null = the chat's.</summary>
    public Ai.PermissionMode? ModeOverride { get; init; }

    /// <summary>One line for the queue strip.</summary>
    public string Summary => Text.ReplaceLineEndings(" ");

    public bool HasImages => Images.Count > 0;
    public string ImagesLabel => Images.Count == 1 ? "1 imagen" : Loc.F("{0} images", Images.Count);
}

/// <summary>A row of the «Running in the background» list.</summary>
public sealed partial class BackgroundRow(BackgroundItem item) : ObservableObject
{
    public int Pid { get; } = item.Pid;
    public DateTime Started { get; } = item.Started;
    public string? ProjectRoot { get; } = item.ProjectRoot;
    public bool ByAgent { get; } = item.ByAgent;
    public string Origin => ByAgent ? Loc.T("started by the AI") : Loc.T("running outside BooSight");
    public string ExeName => item.Name;

    /// <summary>In a workspace: its project (name and colour).</summary>
    public string? Project { get; set; }
    public System.Windows.Media.Brush? ProjectBrush { get; set; }
    public string Title => Project is null || ShowsProjectAsName ? Name : $"{Project} · {Name}";
    /// <summary>The process is named like its project («Shop» of Shop): not repeated.</summary>
    public bool ShowsProjectAsName => string.Equals(Project, Name, StringComparison.OrdinalIgnoreCase);
    public string? NameShown => ShowsProjectAsName ? null : Name;
    /// <summary>The command, if it says more than the name.</summary>
    public string? CommandShown => string.Equals(CommandLine.Trim(), Name, StringComparison.OrdinalIgnoreCase) ? null : CommandLine;

    /// <summary>If it's an API with Swagger: its address (the browser finds it out).</summary>
    [ObservableProperty] public partial string? SwaggerUrl { get; set; }
    /// <summary>Is the home page a website (HTML)? The browser finds out.</summary>
    [ObservableProperty] public partial string? WebUrl { get; set; }
    public string Name { get; } = Path.GetFileNameWithoutExtension(item.Name);
    public string CommandLine { get; } = item.CommandLine;

    /// <summary>Addresses where it listens (a web server): they can be opened in the browser.</summary>
    public IReadOnlyList<string> Urls { get; } = item.Ports.Select(p => $"localhost:{p}").ToList();
    public bool HasUrls => Urls.Count > 0;

    public string Since
    {
        get
        {
            var span = DateTime.Now - item.Started;
            return span.TotalMinutes < 1 ? Loc.T("a moment ago")
                : span.TotalHours < 1 ? Loc.F("{0} min ago", (int)span.TotalMinutes)
                : span.TotalDays < 1 ? Loc.F("{0} h ago", (int)span.TotalHours)
                : Loc.F("{0} d ago", (int)span.TotalDays);
        }
    }
}

/// <summary>
/// Claude asks you questions with options (its AskUserQuestion tool). They're answered here by choosing an option
/// (or several, if the question allows) or writing another answer, and BooSight returns them to Claude.
/// </summary>
public sealed partial class QuestionCard : ObservableObject
{
    public QuestionCard(PermissionRequest request)
    {
        Request = request;
        if (request.Input.ValueKind == System.Text.Json.JsonValueKind.Object &&
            request.Input.TryGetProperty("questions", out var qs) && qs.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var q in qs.EnumerateArray())
            {
                var item = new QuestionItem(q);
                item.AnswerChanged += () => SubmitCommand.NotifyCanExecuteChanged();
                Questions.Add(item);
            }
        }
    }

    public PermissionRequest Request { get; }
    public ObservableCollection<QuestionItem> Questions { get; } = [];
    public string Title => Questions.Count == 1 ? Loc.T("Claude asks you") : Loc.F("Claude asks you {0} questions", Questions.Count);

    [ObservableProperty] public partial bool IsPending { get; set; } = true;
    [ObservableProperty] public partial string? Result { get; set; }

    private bool CanSubmit() => IsPending && Questions.Count > 0 && Questions.All(q => q.IsAnswered);

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanSubmit))]
    private void Submit()
    {
        Request.Answers = Questions.ToDictionary(q => q.Question, q => q.Answer);
        Resolve(PermissionDecision.Allow, string.Join("\n", Questions.Select(q => $"{q.Header}: {q.Answer}")));
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void Skip() => Resolve(PermissionDecision.Deny, Loc.T("Unanswered"));

    public void Resolve(PermissionDecision decision, string result)
    {
        if (!IsPending) return;
        IsPending = false;
        Result = result;
        SubmitCommand.NotifyCanExecuteChanged();
        Request.Decision.TrySetResult(decision);
    }
}

public sealed partial class QuestionItem : ObservableObject
{
    public QuestionItem(System.Text.Json.JsonElement q)
    {
        static string S(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";

        Question = S(q, "question");
        Header = S(q, "header") is { Length: > 0 } h ? h : Loc.T("Question");
        MultiSelect = q.TryGetProperty("multiSelect", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.True;
        if (q.TryGetProperty("options", out var opts) && opts.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var o in opts.EnumerateArray())
                Options.Add(new QuestionOption(S(o, "label"), S(o, "description")));
    }

    public string Question { get; }
    public string Header { get; }
    public bool MultiSelect { get; }
    public string Hint => MultiSelect ? Loc.T("You can choose several") : Loc.T("Choose one");
    public ObservableCollection<QuestionOption> Options { get; } = [];

    /// <summary>Another answer, written by hand.</summary>
    [ObservableProperty] public partial string OtherText { get; set; } = "";

    public event Action? AnswerChanged;

    partial void OnOtherTextChanged(string value)
    {
        // With a single possible answer, writing another one clears the chosen option.
        if (!MultiSelect && value.Trim().Length > 0)
            foreach (var o in Options) o.IsSelected = false;
        AnswerChanged?.Invoke();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void Choose(QuestionOption? option)
    {
        if (option is null) return;
        if (MultiSelect) option.IsSelected = !option.IsSelected;
        else
        {
            foreach (var o in Options) o.IsSelected = o == option;
            OtherText = "";
        }
        AnswerChanged?.Invoke();
    }

    public bool IsAnswered => Answer.Length > 0;

    /// <summary>What's sent to Claude: the chosen label (several, comma-separated) or the written text.</summary>
    public string Answer
    {
        get
        {
            var parts = Options.Where(o => o.IsSelected).Select(o => o.Label).ToList();
            if (OtherText.Trim().Length > 0) parts.Add(OtherText.Trim());
            return string.Join(", ", parts);
        }
    }
}

public sealed partial class QuestionOption(string label, string description) : ObservableObject
{
    public string Label { get; } = label;
    public string Description { get; } = description;
    public bool HasDescription => Description.Length > 0;
    [ObservableProperty] public partial bool IsSelected { get; set; }
}

/// <summary>
/// Consecutive AI actions (read, search, edit, run…) on a single collapsible line:
/// «Read 3 files · 7 searches · edited 2». Expanding it shows them all, one per line.
/// </summary>
public sealed partial class ActivityGroup : ObservableObject
{
    public ActivityGroup(string first) => Add(first);

    /// <summary>
    /// Saved summary of the files a turn changed («Files changed: a.cs (+3 −1), b.cs (new · +20)…»):
    /// shown as «12 files changed» and expands to one per line. Saved again as is.
    /// </summary>
    public static ActivityGroup FromChangedFiles(string infoText)
    {
        var list = infoText[ChangedFilesPrefix.Length..];
        // Each file ends in «)»: split on «), » and give the parenthesis back.
        var parts = list.Split("), ");
        var files = parts.Select((f, i) => i < parts.Length - 1 ? f + ")" : f).Where(f => f.Length > 0).ToList();
        if (files.Count == 0) files.Add(list);
        var g = new ActivityGroup(files[0]) { SavedInfo = infoText };
        foreach (var file in files.Skip(1)) g.Add(file);
        return g;
    }

    // Saved in the chat history: kept in Spanish so chats saved by earlier versions still load.
    public const string ChangedFilesPrefix = "Archivos cambiados: ";

    /// <summary>If not null, the group is a summary of changed files and is saved as this notice.</summary>
    public string? SavedInfo { get; private init; }

    /// <summary>Files summary: each line is a file that can be opened.</summary>
    public bool IsFiles => SavedInfo is not null;

    public ObservableCollection<string> Items { get; } = [];

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    /// <summary>With a single action there's nothing to fold: shown as is.</summary>
    public bool IsSingle => Items.Count == 1;

    public void Add(string text)
    {
        Items.Add(text);
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsSingle));
        OnPropertyChanged(nameof(HasFailures));
    }

    public bool HasFailures => Items.Any(i => i.TrimStart().StartsWith("↳", StringComparison.Ordinal));

    public string Summary
    {
        get
        {
            if (SavedInfo is not null)
                return Items.Count == 1 ? Loc.T("1 file changed: ") + Items[0] : Loc.F("{0} files changed", Items.Count);
            if (Items.Count == 1) return Items[0];
            int Count(params string[] prefixes) => Items.Count(i => prefixes.Any(p => i.StartsWith(p, StringComparison.Ordinal)));
            static string Plural(int n, string one, string many) => n == 1 ? one : many.Replace("{n}", n.ToString());

            var parts = new List<string>();
            int read = Count(Loc.T("Read "));
            int searched = Count(Loc.T("Searched"));
            int edited = Count(Loc.T("Edited "), Loc.T("Wrote "));
            int ran = Count(Loc.T("Ran"));
            int web = Count(Loc.T("Queried "), Loc.T("Searched the web"));
            int asked = Count(Loc.T("Claude wants"), Loc.T("Claude asks"));
            int failed = Items.Count(i => i.TrimStart().StartsWith("↳", StringComparison.Ordinal));
            searched -= Count(Loc.T("Searched the web"));
            if (read > 0) parts.Add(Plural(read, Loc.T("read 1 file"), Loc.T("read {n} files")));
            if (searched > 0) parts.Add(Plural(searched, Loc.T("1 search"), Loc.T("{n} searches")));
            if (edited > 0) parts.Add(Plural(edited, Loc.T("edited 1 file"), Loc.T("edited {n} files")));
            if (ran > 0) parts.Add(Plural(ran, Loc.T("ran 1 command"), Loc.T("ran {n} commands")));
            if (web > 0) parts.Add(Plural(web, Loc.T("1 web lookup"), Loc.T("{n} web lookups")));
            if (asked > 0) parts.Add(Plural(asked, Loc.T("1 permission"), Loc.T("{n} permissions")));
            int other = Items.Count - read - searched - edited - ran - web - asked - failed;
            if (other > 0) parts.Add(Plural(other, Loc.T("1 more action"), Loc.T("{n} more actions")));
            if (failed > 0) parts.Add(Plural(failed, Loc.T("1 failed"), Loc.T("{n} failed")));
            var text = string.Join(" · ", parts);
            return text.Length == 0 ? Loc.F("{0} actions", Items.Count) : char.ToUpper(text[0]) + text[1..];
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;
}

/// <summary>A file found when searching the project: the file and its folder (to tell two «README.md» apart).</summary>
public sealed record FileSearchHit(FileNode Node, string Folder)
{
    public string Name => Node.Name;
    public bool HasFolder => Folder.Length > 0;

    /// <summary>The folder for reading: «src › OnlineShop.Api › Endpoints». At the project root, «project root».</summary>
    public string FolderDisplay => Folder.Length == 0 ? Loc.T("project root") : string.Join(" › ", Parts);

    /// <summary>
    /// The folder shortened in the middle if long: you see where it starts and, above all, which folder it ends in
    /// («.deps › … › Vault.Api › Endpoints»), which is what gets cut if trimmed at the end.
    /// </summary>
    public string FolderShort
    {
        get
        {
            if (Folder.Length == 0) return Loc.T("project root");
            var parts = Parts;
            if (string.Join(" › ", parts).Length <= 34 || parts.Length <= 3) return string.Join(" › ", parts);
            return Loc.F("{0} › … › {1} › {2}", parts[0], parts[^2], parts[^1]);
        }
    }

    private string[] Parts => Folder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>One of the bottom panel's terminals: its tab (folder name) and the control that draws it.</summary>
public sealed partial class TerminalSession(string title, string folder, System.Windows.FrameworkElement control, bool isReadOnly = false)
    : ObservableObject
{
    private string _title = title;
    /// <summary>The tab's name (tests add ✓ or ✗ when done).</summary>
    public string Title { get => _title; set => SetProperty(ref _title, value); }
    public string Folder { get; } = folder;
    public System.Windows.FrameworkElement Control { get; } = control;

    /// <summary>
    /// The AI's one: shows the commands it runs and their output as they arrive; you can't type in it.
    /// </summary>
    public bool IsReadOnly { get; } = isReadOnly;

    /// <summary>It can be closed even though you don't type in it like a terminal (the git console).</summary>
    public bool CanClose { get; init; }
    /// <summary>Does it get its ✕? Normal terminals and closable ones; the AI's one doesn't.</summary>
    public bool ShowClose => !IsReadOnly || CanClose;
    /// <summary>The «read-only» lock (the git console can be typed in, even though it isn't a terminal).</summary>
    public bool ShowLock => IsReadOnly && !CanClose;

    /// <summary>The one being viewed.</summary>
    [ObservableProperty] public partial bool IsActive { get; set; }

    /// <summary>Something new came out since it was last looked at (dot on the tab).</summary>
    [ObservableProperty] public partial bool HasNews { get; set; }

    private static int _nextId;
    /// <summary>The short id the AI uses with the terminal_* tools («t3»).</summary>
    public string Id { get; } = "t" + System.Threading.Interlocked.Increment(ref _nextId);

    /// <summary>Shared with the AI (see <see cref="SharedTerminals"/>): not at all, to read, or to read and type.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsShared), nameof(IsShareWrite), nameof(ShareLabel), nameof(ShareTip))]
    public partial TerminalShare Share { get; set; }

    public bool IsShared => Share != TerminalShare.None;
    public bool IsShareWrite => Share == TerminalShare.Write;
    /// <summary>The label on the tab while it's shared.</summary>
    public string ShareLabel => Share switch { TerminalShare.Read => Loc.T("AI · read"), TerminalShare.Write => Loc.T("AI · write"), _ => "" };
    public string ShareTip => Share switch
    {
        TerminalShare.Read => Loc.T("Shared with the AI: it can read what comes out in this terminal since you shared it."),
        TerminalShare.Write => Loc.T("Shared with the AI: it can read this terminal and propose commands; you accept each one before it's sent."),
        _ => "",
    };

    /// <summary>Where the AI's view starts: what came out before sharing isn't shown to it.</summary>
    internal int ShareFrom { get; set; }
    /// <summary>Up to where the AI has already seen (terminal_wait returns what comes after).</summary>
    internal int AgentCursor { get; set; }
    /// <summary>«Accept all» during the session: until when.</summary>
    internal DateTime ApproveAllUntil { get; set; }
}

/// <summary>How a terminal is shared with the AI.</summary>
public enum TerminalShare { None, Read, Write }

/// <summary>An option in a small dropdown (model, effort): the key sent to the AI (null = default) and what's shown.</summary>
public sealed record ChoiceOption(string? Key, string Label, string Tooltip)
{
    public override string ToString() => Label; // what screen readers read
}

/// <summary>A bar of the effort indicator (height in pixels and whether it's lit).</summary>
public sealed record EffortBar(double Height, bool On);

/// <summary>
/// Summary at the end of each answer: AI and model, how long it took, what it did (actions, agents, files) and what it
/// spent (context used, new and written tokens). Saved with the conversation.
/// </summary>
public sealed record TurnSummary(string Provider, string? Model, int Seconds, long Context, long Fresh, long Written,
    int Actions, int Agents, int Files, bool Stopped, long ContextWindow = 0)
{
    private static string K(long n) => Ai.ClaudeCodeProvider.Tokens(n);

    public string Title => Model is { Length: > 0 } m ? $"{Provider} · {m}" : Provider;
    public string DurationText => Seconds < 60 ? $"{Seconds} s" : Loc.F("{0} min {1} s", Seconds / 60, Seconds % 60);
    public string ActionsText => Actions == 1 ? Loc.T("1 action") : Loc.F("{0} actions", Actions);
    public string AgentsText => Loc.F("{0} agents", Agents);
    public string FilesText => Files == 1 ? Loc.T("1 file") : Loc.F("{0} files", Files);
    public bool HasAgents => Agents > 1;
    public bool HasFiles => Files > 0;
    public bool HasTokens => Context + Fresh + Written > 0;

    /// <summary>
    /// How far the model's memory goes: what the AI says (Claude Code gives it at the end of each answer); if it doesn't
    /// say, 200k, or 1M if it has already gone past 200k.
    /// </summary>
    public long ContextMax => ContextWindow > 0 ? ContextWindow : Context > 200_000 ? 1_000_000 : 200_000;
    public bool KnowsWindow => ContextWindow > 0;
    public double ContextPercent => Math.Min(100, Context * 100.0 / ContextMax);
    public string ContextText => $"{K(Context)} de {K(ContextMax)}";
    /// <summary>ok · high (over 70%: it'll summarise the conversation soon) · full (over 90%).</summary>
    public string ContextLevel => ContextPercent >= 90 ? "full" : ContextPercent >= 70 ? "high" : "ok";
    public string ContextTip =>
        Loc.T("Context: what this conversation takes up in the AI's working memory (your messages, its replies, the files ") +
        Loc.F("it has read…): {0}, {1:0}%", ContextText, ContextPercent) + (KnowsWindow ? "." : Loc.T(" (assumed memory size: this AI doesn't say).")) + " " +
        (ContextLevel == "ok" ? Loc.T("There's plenty of room.")
            : Loc.T("When it fills up, the AI summarizes what came before and details get lost: if you're going to change topic, start a new conversation."));
    public string FreshText => Loc.F("{0} new", K(Fresh));
    public string WrittenText => Loc.F("{0} written", K(Written));

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(this);

    public static TurnSummary? FromJson(string json)
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<TurnSummary>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }
}

/// <summary>Thin separator in the chat («Conversation from 19/11 10:57 · Claude Code» and below «Type to continue it»).</summary>
public sealed record ChatDivider(string Text, string? Sub)
{
    public bool IsSwitch { get; init; }
}
