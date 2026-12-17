using System.Collections.Concurrent;
using System.IO;

namespace Boo.Workspace;

/// <summary>An AI step: a file that changed, with how it was just before and how it ended up.</summary>
public sealed class Step
{
    public required int Index { get; init; }
    public required DateTime Time { get; init; }
    public required string FullPath { get; init; }
    public required string RelPath { get; init; }
    /// <summary>How it was before this step (null = didn't exist).</summary>
    public byte[]? Before { get; init; }
    /// <summary>false if it was binary or very large before: it can't be reverted to.</summary>
    public bool Restorable { get; init; } = true;
    /// <summary>How it ended up (null = deleted).</summary>
    public byte[]? After { get; init; }
    /// <summary>What the AI said it was doing at that moment («Edited Program.cs»).</summary>
    public string Label { get; init; } = "";
    public string TimeText => Time.ToString("HH:mm:ss");
    public string Text => Label.Length > 0 ? Label : (After is null ? Loc.F("Deleted {0}", RelPath) : Before is null ? Loc.F("Created {0}", RelPath) : Loc.F("Changed {0}", RelPath));
}

/// <summary>
/// Checkpoints within a turn: while the AI works the project folders are watched and each file it
/// writes is recorded as a step, with its previous content. That way you can go back to before any step, not just
/// to before the whole turn. What was there before the first change comes from the snapshot taken at the start (<see cref="Checkpoint"/>).
/// </summary>
public sealed class StepRecorder : IDisposable
{
    private const long MaxBytes = 512 * 1024;

    private readonly Checkpoint _start;
    private readonly string _root;
    private readonly Func<string> _label;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, DateTime> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (byte[]? Content, bool Restorable)> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _flush;
    private readonly object _gate = new();

    public List<Step> Steps { get; } = [];

    public StepRecorder(Checkpoint start, string root, IReadOnlyList<string> extras, Func<string> currentLabel)
    {
        _start = start;
        _root = root;
        _label = currentLabel;
        foreach (var dir in extras.Prepend(root))
        {
            try
            {
                var w = new FileSystemWatcher(dir) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                w.Changed += (_, e) => Touch(e.FullPath);
                w.Created += (_, e) => Touch(e.FullPath);
                w.Deleted += (_, e) => Touch(e.FullPath);
                w.Renamed += (_, e) => { Touch(e.OldFullPath); Touch(e.FullPath); };
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        }
        _flush = new Timer(_ => Flush(false), null, 300, 300);
    }

    private void Touch(string path)
    {
        if (Ignored(path)) return;
        _pending[path] = DateTime.UtcNow;
    }

    private bool Ignored(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(p => ProjectFiles.IgnoredDirs.Contains(p)) || Directory.Exists(path);
    }

    /// <summary>Records whatever has been still for a moment (or everything, when finishing).</summary>
    private void Flush(bool all)
    {
        foreach (var (path, when) in _pending.ToArray())
        {
            if (!all && DateTime.UtcNow - when < TimeSpan.FromMilliseconds(250)) continue;
            _pending.TryRemove(path, out _);
            Record(path);
        }
    }

    private void Record(string full)
    {
        byte[]? now = null;
        try
        {
            if (File.Exists(full))
            {
                if (new FileInfo(full).Length > MaxBytes) return;
                now = File.ReadAllBytes(full);
                if (ProjectFiles.LooksBinary(now)) return;
            }
        }
        catch (IOException) { _pending[full] = DateTime.UtcNow; return; } // still being written: again later
        catch (UnauthorizedAccessException) { return; }

        lock (_gate)
        {
            (byte[]? Content, bool Restorable) before;
            if (!_last.TryGetValue(full, out before)) before = _start.BeforeOf(full);
            if (Same(before.Content, now)) return; // saved unchanged: not a step
            var rel = RelOf(full);
            Steps.Add(new Step
            {
                Index = Steps.Count, Time = DateTime.Now, FullPath = full, RelPath = rel,
                Before = before.Content, Restorable = before.Restorable, After = now, Label = _label(),
            });
            _last[full] = (now, true);
        }
    }

    private string RelOf(string full)
    {
        var rel = Path.GetRelativePath(_root, full);
        return rel.StartsWith("..") ? Path.GetFileName(full) : rel.Replace('\\', '/');
    }

    private static bool Same(byte[]? a, byte[]? b) =>
        a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);

    /// <summary>Stops watching and records whatever was pending.</summary>
    public List<Step> Finish()
    {
        _flush.Dispose();
        foreach (var w in _watchers) w.Dispose();
        Flush(true);
        lock (_gate) return [.. Steps];
    }

    public void Dispose()
    {
        _flush.Dispose();
        foreach (var w in _watchers) w.Dispose();
    }

    /// <summary>
    /// Goes back to how everything was right before step <paramref name="from"/> (undoes that step and the following ones).
    /// Returns what couldn't be touched (because it changed afterwards or was binary).
    /// </summary>
    public static List<string> RestoreBefore(IReadOnlyList<Step> steps, int from)
    {
        var problems = new List<string>();
        foreach (var file in steps.Where(s => s.Index >= from).GroupBy(s => s.FullPath, StringComparer.OrdinalIgnoreCase))
        {
            var first = file.OrderBy(s => s.Index).First();
            var last = file.OrderBy(s => s.Index).Last();
            if (!first.Restorable) { problems.Add(Loc.F("{0}: it was binary or very large before, I'm not touching it.", first.RelPath)); continue; }
            try
            {
                byte[]? now = File.Exists(first.FullPath) ? File.ReadAllBytes(first.FullPath) : null;
                if (!Same(now, last.After)) { problems.Add(Loc.F("{0} changed afterwards; so as not to lose those changes, I'm not touching it.", first.RelPath)); continue; }
                if (first.Before is null) { if (File.Exists(first.FullPath)) File.Delete(first.FullPath); }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(first.FullPath)!);
                    File.WriteAllBytes(first.FullPath, first.Before);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{first.RelPath}: {ex.Message}");
            }
        }
        return problems;
    }
}

/// <summary>For «Redo» after going back: how the files were before undoing and how they ended up.</summary>
public sealed partial class RedoCard : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private readonly List<(string Path, byte[]? Before, byte[]? After)> _files;

    private RedoCard(string text, List<(string, byte[]?, byte[]?)> files) { Text = text; _files = files; }

    public string Text { get; }
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] public partial bool IsDone { get; set; }

    /// <summary>Snapshot of these files before undoing; call <see cref="Complete"/> after undoing.</summary>
    public static RedoCard Begin(string text, IEnumerable<string> paths) =>
        new(text, paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => (p, Read(p), (byte[]?)null)).ToList());

    public void Complete()
    {
        for (int i = 0; i < _files.Count; i++) _files[i] = (_files[i].Path, _files[i].Before, Read(_files[i].Path));
    }

    public bool ChangedAnything => _files.Any(f => !Same(f.Before, f.After));

    /// <summary>Leaves it as before undoing. Returns the files it didn't touch because they changed again.</summary>
    public List<string> Redo()
    {
        var skipped = new List<string>();
        foreach (var (path, before, after) in _files)
        {
            try
            {
                if (!Same(Read(path), after)) { skipped.Add(System.IO.Path.GetFileName(path)); continue; }
                if (before is null) { if (File.Exists(path)) File.Delete(path); }
                else { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!); File.WriteAllBytes(path, before); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped.Add(System.IO.Path.GetFileName(path)); }
        }
        IsDone = true;
        return skipped;
    }

    private static byte[]? Read(string p)
    {
        try { return File.Exists(p) ? File.ReadAllBytes(p) : null; }
        catch (IOException) { return null; }
    }

    private static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
}
