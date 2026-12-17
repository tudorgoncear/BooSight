using System.IO;

namespace Boo.Workspace;

/// <summary>
/// Create files and folders and rename them from the tree. Validates the name as Windows would, never overwrites
/// anything existing and, when renaming, open tabs follow the file (those with changes are saved first).
/// </summary>
public sealed partial class WorkspaceViewModel
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Why that name isn't valid, or null if it is. When creating, subfolders are allowed («src/utils/date.ts» creates them all).
    /// </summary>
    public static string? CheckName(string name, bool allowSubfolders)
    {
        if (string.IsNullOrWhiteSpace(name)) return Loc.T("Type a name.");
        if (!allowSubfolders && (name.Contains('/') || name.Contains('\\'))) return Loc.T("The name can't contain / or \\.");
        foreach (var part in name.Split('/', '\\'))
        {
            if (part.Length == 0 || part == "." || part == "..") return Loc.T("That name isn't valid.");
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return Loc.T("Windows doesn't allow these characters: \\ / : * ? \" < > |");
            if (part.EndsWith('.') || part.EndsWith(' ')) return Loc.T("Windows doesn't allow names ending in a dot or a space.");
            if (ReservedNames.Contains(Path.GetFileNameWithoutExtension(part))) return Loc.F("“{0}” is a reserved Windows name.", part);
        }
        return null;
    }

    /// <summary>Creates a file (and opens it) or a folder inside <paramref name="folder"/>. Returns the error, or null.</summary>
    public string? CreateEntry(string folder, string name, bool directory)
    {
        name = name.Trim();
        if (CheckName(name, allowSubfolders: true) is { } bad) return bad;
        var path = Path.GetFullPath(Path.Combine(folder, name.Replace('/', Path.DirectorySeparatorChar)));
        if (File.Exists(path) || Directory.Exists(path)) return Loc.F("There's already something called “{0}” here.", Path.GetFileName(path));
        try
        {
            if (directory) Directory.CreateDirectory(path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // With its template: the C# class with its namespace, the Go package, the React component… (or empty)
                var text = Services.FileTemplates.For(path, RootOf(path) ?? Root);
                using (var fs = new FileStream(path, FileMode.CreateNew))
                    if (!string.IsNullOrEmpty(text)) fs.Write(new System.Text.UTF8Encoding(false).GetBytes(text));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Loc.F("Couldn't create it: {0}", ex.Message);
        }
        RevealInTree(path);
        if (!directory) Open(new FileNode(Path.GetFileName(path), path, false), preview: false);
        return null;
    }

    /// <summary>Opens for editing the template for new files with that extension (if there's none, creates it from the built-in one).</summary>
    public void EditTemplate(string ext, string sampleDir)
    {
        try
        {
            var path = Services.FileTemplates.EnsureUserTemplate(ext, sampleDir, RootOf(Path.Combine(sampleDir, "x")) ?? Root);
            Open(new FileNode(Path.GetFileName(path), path, false), preview: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Services.Troubles.Report(Services.Doctor.Failed(Loc.T("Couldn't open the template"), ex));
        }
    }

    /// <summary>Renames a file or a folder. Open tabs inside it move to the new path. Returns the error, or null.</summary>
    public string? RenameEntry(FileNode node, string newName)
    {
        newName = newName.Trim();
        if (newName == node.Name) return null;
        if (CheckName(newName, allowSubfolders: false) is { } bad) return bad;
        var oldPath = node.FullPath;
        var newPath = Path.Combine(Path.GetDirectoryName(oldPath)!, newName);
        bool caseOnly = string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (File.Exists(newPath) || Directory.Exists(newPath))) return Loc.F("There's already something called “{0}” here.", newName);

        // What goes with it: the contents of a folder, or Counter.razor.cs / .css with Counter.razor.
        List<string> companions = node.IsDirectory || caseOnly ? [] : Directory.EnumerateFiles(Path.GetDirectoryName(oldPath)!)
            .Where(f => FileNode.IsCompanionOf(f, oldPath)).ToList();
        bool IsUnder(string p) => string.Equals(p, oldPath, StringComparison.OrdinalIgnoreCase)
                                  || p.StartsWith(oldPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                  || companions.Contains(p, StringComparer.OrdinalIgnoreCase);
        var open = Documents.Where(d => !d.IsDiff && IsUnder(d.FullPath)).ToList();
        foreach (var d in open.Where(d => d.IsDirty))
            if (!TrySave(d)) return Loc.F("Couldn't save {0} before renaming.", d.FileName);

        try
        {
            void Move(string from, string to) { if (node.IsDirectory) Directory.Move(from, to); else File.Move(from, to); }
            // Changing only case («readme.md» → «README.md»): Windows needs an intermediate step.
            if (caseOnly)
            {
                var tmp = oldPath + ".boo-renombrando";
                Move(oldPath, tmp);
                Move(tmp, newPath);
            }
            else
            {
                Move(oldPath, newPath);
                foreach (var c in companions)
                    try { File.Move(c, newPath + c[oldPath.Length..]); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Services.BooLog.Error("rename " + c, ex); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return node.IsDirectory
                ? Loc.F("Couldn't rename it (is something using the folder, like a running project?): {0}", ex.Message)
                : Loc.F("Couldn't rename it: {0}", ex.Message);
        }

        // Tabs follow the file, in place and with their state.
        foreach (var d in open)
        {
            var moved = newPath + d.FullPath[oldPath.Length..];
            try
            {
                var nd = EditorDocument.OpenFile(Root, moved);
                nd.IsPreview = d.IsPreview;
                nd.IsPinned = d.IsPinned;
                int i = Documents.IndexOf(d);
                bool active = ActiveDocument == d;
                nd.IsInPane = d.IsInPane;
                Documents[i] = nd;
                int m = _mru.IndexOf(d);
                if (m >= 0) _mru[m] = nd;
                if (active) ActiveDocument = nd;
            }
            catch (Exception ex) { Services.BooLog.Error("reopen after renaming " + moved, ex); }
        }
        SaveSessionIfReady();
        RevealInTree(newPath);
        return null;
    }

    /// <summary>Rereads the tree (without closing what you had open), expands down to <paramref name="path"/> and selects it.</summary>
    public void RevealInTree(string path)
    {
        ReloadTree();
        IEnumerable<FileNode> level = Tree;
        while (true)
        {
            var n = level.FirstOrDefault(x => string.Equals(x.FullPath, path, StringComparison.OrdinalIgnoreCase)
                                              || path.StartsWith(x.FullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                              || !x.IsDirectory && x.Children.Count > 0 && path.StartsWith(x.FullPath + ".", StringComparison.OrdinalIgnoreCase));
            if (n is null) return;
            if (string.Equals(n.FullPath, path, StringComparison.OrdinalIgnoreCase)) { n.IsSelected = true; return; }
            n.IsExpanded = true;
            level = n.Children;
        }
    }
}
