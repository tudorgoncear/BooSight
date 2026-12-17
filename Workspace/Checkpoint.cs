using System.IO;
using System.Text;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;

namespace Boo.Workspace;

public enum ChangeKind { Modified, Added, Deleted }

public enum DiffLineKind { Context, Added, Removed, Gap }

public sealed record DiffLine(DiffLineKind Kind, int? OldNumber, int? NewNumber, string Text);

/// <summary>A file the AI changed in a turn, with its previous content so it can be undone.</summary>
/// <param name="After">How it ended up at the end of the turn (only in saved history changes; otherwise the file is read).</param>
public sealed record FileChange(string Root, string RelPath, ChangeKind Kind, byte[]? Before, int Added, int Removed, byte[]? After = null)
{
    public string FullPath => Path.Combine(Root, RelPath);

    public string Summary => Kind switch
    {
        ChangeKind.Added => Loc.F("new · +{0}", Added),
        ChangeKind.Deleted => Loc.F("deleted · −{0}", Removed),
        _ => $"+{Added} −{Removed}",
    };

    /// <summary>
    /// Puts the file back as it was before the turn. If you changed it afterwards (it's no longer as the AI left it),
    /// it doesn't touch it: throws a notice instead of overwriting your work.
    /// </summary>
    public void Revert()
    {
        if (ChangedSince())
            throw new InvalidOperationException(Loc.F("{0} changed after this turn, so I'm not touching it so as not to lose your work.", RelPath));
        if (Before is null) { if (File.Exists(FullPath)) File.Delete(FullPath); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(FullPath)!);
        File.WriteAllBytes(FullPath, Before);
    }

    /// <summary>Is the file no longer as the AI left it? (With no after snapshot, from old changes, it's assumed fine.)</summary>
    public bool ChangedSince()
    {
        try
        {
            if (Kind == ChangeKind.Deleted) return File.Exists(FullPath); // the AI deleted it and someone created it again
            if (After is null || (After.Length == 0 && Kind != ChangeKind.Added)) return false; // no after snapshot
            if (!File.Exists(FullPath)) return Kind == ChangeKind.Modified; // you deleted it
            return !File.ReadAllBytes(FullPath).AsSpan().SequenceEqual(After);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; } // locked: better not to touch it
    }

    public string BeforeText => Before is null ? "" : Checkpoint.Decode(Before);

    public string AfterText => After is not null ? Checkpoint.Decode(After)
                             : File.Exists(FullPath) ? Checkpoint.Decode(File.ReadAllBytes(FullPath)) : "";
}

/// <summary>
/// Snapshot of the project's text files before the AI acts.
/// At the end of the turn it's compared to know what changed, without depending on git.
/// </summary>
public sealed class Checkpoint
{
    private const long MaxBytes = 512 * 1024;
    private readonly string _root;
    private readonly Dictionary<string, (long Length, DateTime Write, byte[]? Content)> _files = new(StringComparer.OrdinalIgnoreCase);

    private readonly IReadOnlyList<string> _extras;

    private Checkpoint(string root, IReadOnlyList<string> extras) { _root = root; _extras = extras; }

    /// <summary>
    /// Paths are stored relative to the main folder: those from other folders become «..\Shop_OrdersService\…»
    /// (that way <see cref="FileChange.FullPath"/> still works and the AI understands them the same).
    /// </summary>
    public static Checkpoint Take(string root, IReadOnlyList<string>? extras = null)
    {
        var cp = new Checkpoint(root, extras ?? []);
        foreach (var f in cp.AllFiles())
        {
            var rel = Path.GetRelativePath(root, f);
            try
            {
                var info = new FileInfo(f);
                byte[]? content = null;
                if (info.Length <= MaxBytes)
                {
                    var bytes = File.ReadAllBytes(f);
                    if (!ProjectFiles.LooksBinary(bytes)) content = bytes;
                }
                cp._files[rel] = (info.Length, info.LastWriteTimeUtc, content);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Locked (a CSV open in Excel…): note that it existed, without content. That way it doesn't count as «new»
                // and «Undo» never deletes it.
                cp._files[rel] = (-1, DateTime.MinValue, null);
            }
        }
        return cp;
    }

    /// <summary>How a file was when the snapshot was taken: (null, true) if it didn't exist; (null, false) if binary or very large.</summary>
    public (byte[]? Content, bool Restorable) BeforeOf(string fullPath)
    {
        var rel = Path.GetRelativePath(_root, fullPath);
        if (!_files.TryGetValue(rel, out var f)) return (null, true);
        return f.Content is null ? (null, false) : (f.Content, true);
    }

    private IEnumerable<string> AllFiles() => _extras.Prepend(_root).SelectMany(ProjectFiles.Enumerate);

    public List<FileChange> Compare()
    {
        var changes = new List<FileChange>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in AllFiles())
        {
            var rel = Path.GetRelativePath(_root, f);
            seen.Add(rel);
            // A file disappearing right now (a build's .tmp) mustn't take down the end of the turn.
            try
            {
                var info = new FileInfo(f);
                if (!_files.TryGetValue(rel, out var old))
                {
                    if (info.Length > MaxBytes) continue;
                    var now = SafeRead(f);
                    if (now is null || ProjectFiles.LooksBinary(now)) continue;
                    changes.Add(new FileChange(_root, rel, ChangeKind.Added, null, CountLines(Decode(now)), 0, now));
                    continue;
                }

                if (old.Length == info.Length && old.Write == info.LastWriteTimeUtc) continue;
                if (old.Content is null) continue; // binary, large or locked: can't be shown or undone

                var after = SafeRead(f);
                if (after is null || after.AsSpan().SequenceEqual(old.Content)) continue;

                var diff = Diff(Decode(old.Content), Decode(after));
                changes.Add(new FileChange(_root, rel, ChangeKind.Modified, old.Content,
                    diff.Count(d => d.Kind == DiffLineKind.Added), diff.Count(d => d.Kind == DiffLineKind.Removed), after));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        foreach (var (rel, old) in _files)
            if (!seen.Contains(rel) && old.Content is not null && !File.Exists(Path.Combine(_root, rel)))
                changes.Add(new FileChange(_root, rel, ChangeKind.Deleted, old.Content, 0, CountLines(Decode(old.Content))));

        return changes.OrderBy(c => c.RelPath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Line-by-line diff. With context ≥ 0 only those lines around each change show (the rest is summarised as
    /// «⋯ N unchanged lines»); with context &lt; 0, the whole file with deletions and additions in place.
    /// </summary>
    public static IReadOnlyList<DiffLine> Diff(string before, string after, int context = 3)
    {
        var model = InlineDiffBuilder.Diff(before, after, ignoreWhiteSpace: false);
        var all = new List<DiffLine>();
        int oldN = 0, newN = 0;
        foreach (var l in model.Lines)
        {
            switch (l.Type)
            {
                case ChangeType.Inserted: all.Add(new(DiffLineKind.Added, null, ++newN, l.Text)); break;
                case ChangeType.Deleted: all.Add(new(DiffLineKind.Removed, ++oldN, null, l.Text)); break;
                default: all.Add(new(DiffLineKind.Context, ++oldN, ++newN, l.Text)); break;
            }
        }

        if (context < 0) return all;
        int ctx = context;
        var keep = new bool[all.Count];
        for (int i = 0; i < all.Count; i++)
            if (all[i].Kind != DiffLineKind.Context)
                for (int j = Math.Max(0, i - ctx); j <= Math.Min(all.Count - 1, i + ctx); j++) keep[j] = true;

        var result = new List<DiffLine>();
        for (int i = 0; i < all.Count; i++)
        {
            if (keep[i]) { result.Add(all[i]); continue; }
            int start = i;
            while (i + 1 < all.Count && !keep[i + 1]) i++;
            result.Add(new(DiffLineKind.Gap, null, null, Loc.F("⋯ {0} unchanged lines", i - start + 1)));
        }
        return result;
    }

    public static string Decode(byte[] bytes) => Decode(bytes, out _);

    static Checkpoint() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // Windows-1252 and friends

    /// <summary>
    /// A file's text and what encoding it had: BOM (UTF-8, UTF-16) if it has one; otherwise UTF-8 if valid; otherwise
    /// Windows-1252 (old .bat, .sql or .cs files with «año»). That way saving writes it back the same and accents aren't lost.
    /// </summary>
    public static string Decode(byte[] bytes, out Encoding encoding)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { encoding = new UTF8Encoding(true); return encoding.GetString(bytes, 3, bytes.Length - 3); }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { encoding = new UnicodeEncoding(false, true); return encoding.GetString(bytes, 2, bytes.Length - 2); }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { encoding = new UnicodeEncoding(true, true); return encoding.GetString(bytes, 2, bytes.Length - 2); }
        try
        {
            encoding = new UTF8Encoding(false);
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            encoding = Encoding.GetEncoding(1252);
            return encoding.GetString(bytes);
        }
    }

    private static int CountLines(string s) => s.Length == 0 ? 0 : s.Split('\n').Length;

    private static byte[]? SafeRead(string f)
    {
        try { return File.ReadAllBytes(f); } catch (IOException) { return null; }
    }
}
