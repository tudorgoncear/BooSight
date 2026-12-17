using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Media;
using Boo.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using DiffPlex;

namespace Boo.Workspace;

/// <summary>
/// Review by decision, not by file: a turn's changes are grouped by the explained decision that produced them
/// («Cache the catalogue», «Date index»…), and each group is accepted or undone separately.
///
/// Each file is split into chunks (the diff's hunks). A chunk goes to the decision that names that file; if several
/// name it, to the one whose code (the snippet or lines the AI gave) is closest to that chunk. Whatever no
/// decision explains goes to «Other changes». Undoing a decision reverts only its chunks, even if they share
/// a file with another.
/// </summary>
public static class DecisionReview
{
    /// <summary>Groups the turn's changes by the explanations that arrived during the turn. Empty if there were none.</summary>
    public static List<DecisionGroup> Group(IReadOnlyList<ChangeRow> rows, IReadOnlyList<Explanation> decisions)
    {
        if (decisions.Count == 0 || rows.Count == 0) return [];
        var groups = decisions.Select(e => new DecisionGroup(e)).ToList();
        var other = new DecisionGroup(null);

        foreach (var row in rows)
        {
            var file = new FileHunks(row);
            var candidates = groups.Where(g => Mentions(g.Explanation!, row.Change)).ToList();
            for (int i = 0; i < file.Count; i++)
            {
                var g = candidates.Count switch
                {
                    0 => other,
                    1 => candidates[0],
                    _ => Closest(candidates, row.Change, file, i),
                };
                g.Add(file, i);
            }
        }

        var result = groups.Where(g => g.Parts.Count > 0).ToList();
        if (other.Parts.Count > 0) result.Add(other);
        foreach (var g in result) g.Finish();
        return result;
    }

    /// <summary>Does the explanation name this file (in files or in lines)?</summary>
    private static bool Mentions(Explanation e, FileChange c) =>
        e.Files.Concat(e.Lines.Select(PathOf)).Any(f => SamePath(f, c));

    /// <summary>«Services/X.cs:12-20» → «Services/X.cs» (without touching the drive letter «C:\…»).</summary>
    private static string PathOf(string line)
    {
        var m = System.Text.RegularExpressions.Regex.Match(line.Trim(), @"^(?<p>.*?)(?::|#L)\d+(?:\s*[-–]\s*L?\d+)?$");
        return m.Success ? m.Groups["p"].Value : line;
    }

    private static bool SamePath(string f, FileChange c)
    {
        var p = Norm(f);
        if (p.Length == 0) return false;
        var rel = Norm(c.RelPath);
        var full = Norm(c.FullPath);
        return string.Equals(p, rel, StringComparison.OrdinalIgnoreCase)
            || rel.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase)
            || p.EndsWith("/" + rel, StringComparison.OrdinalIgnoreCase)
            || full.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, full, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Several decisions touch the file: the one whose code is closest to this chunk wins.</summary>
    private static DecisionGroup Closest(List<DecisionGroup> candidates, FileChange c, FileHunks file, int hunk)
    {
        var (from, to) = file.NewRange(hunk);
        DecisionGroup best = candidates[0];
        int bestDistance = int.MaxValue;
        foreach (var g in candidates)
        {
            var r = RangeOf(g.Explanation!, c, file.NewLines);
            if (r is not { } range) continue;
            int d = range.To < from ? from - range.To : range.From > to ? range.From - to : 0;
            if (d < bestDistance) { bestDistance = d; best = g; }
        }
        return best;
    }

    private static (int From, int To)? RangeOf(Explanation e, FileChange c, string[] lines)
    {
        if (WhyMarks.FindSnippet(e.CodeSnippet, lines) is { } found) return found;
        foreach (var l in e.Lines)
        {
            var m = System.Text.RegularExpressions.Regex.Match(l, @"^(?<p>.*?)(?::|#L)(?<a>\d+)(?:\s*[-–]\s*L?(?<b>\d+))?$");
            if (!m.Success || !SamePath(m.Groups["p"].Value, c)) continue;
            int a = int.Parse(m.Groups["a"].Value), b = m.Groups["b"].Success ? int.Parse(m.Groups["b"].Value) : a;
            return (Math.Min(a, b), Math.Max(a, b));
        }
        return null;
    }

    private static string Norm(string p) => p.Trim().Replace('\\', '/').TrimStart('.', '/');
}

/// <summary>A changed file, split into the diff's chunks. Knows how to rebuild the file with some chunks undone and others not.</summary>
public sealed class FileHunks
{
    private readonly DiffPlex.Model.DiffBlock[] _blocks;
    private readonly string[] _old;
    private readonly bool[] _reverted;
    private readonly string _newline;
    private readonly bool _endsWithNewline;
    private readonly bool _bom;
    /// <summary>How the file must be on disk now (otherwise someone changed it afterwards and it isn't touched).</summary>
    private string _expected;

    public FileHunks(ChangeRow row)
    {
        Row = row;
        var before = row.Change.BeforeText;
        var after = row.Change.AfterText;
        var diff = new Differ().CreateLineDiffs(before, after, ignoreWhitespace: false);
        _blocks = [.. diff.DiffBlocks];
        _old = [.. diff.PiecesOld];
        NewLines = [.. diff.PiecesNew];
        _reverted = new bool[Math.Max(1, _blocks.Length)];
        _newline = after.Contains("\r\n") || (after.Length == 0 && before.Contains("\r\n")) ? "\r\n" : "\n";
        _endsWithNewline = after.EndsWith('\n') || (after.Length == 0 && before.EndsWith('\n'));
        _bom = row.Change.After is { Length: >= 3 } b && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
        _expected = after;
    }

    public ChangeRow Row { get; }
    public string[] NewLines { get; }

    /// <summary>How many chunks (if the diff gives none, e.g. a binary file, the whole file is one chunk).</summary>
    public int Count => Math.Max(1, _blocks.Length);

    public int Added(int i) => _blocks.Length == 0 ? Row.Change.Added : _blocks[i].InsertCountB;
    public int Removed(int i) => _blocks.Length == 0 ? Row.Change.Removed : _blocks[i].DeleteCountA;

    /// <summary>Lines (1…n) of the new file the chunk covers.</summary>
    public (int From, int To) NewRange(int i)
    {
        if (_blocks.Length == 0) return (1, Math.Max(1, NewLines.Length));
        var b = _blocks[i];
        int from = b.InsertStartB + 1;
        return (from, from + Math.Max(0, b.InsertCountB - 1));
    }

    public bool IsReverted(int i) => _reverted[i];
    public bool AllReverted => _reverted.All(r => r);

    /// <summary>Undoes these chunks on disk. Returns an error if the file changed after the turn.</summary>
    public string? Revert(IEnumerable<int> hunks)
    {
        if (Row.IsReverted) return null; // the whole file was already undone (from «by file»): it isn't someone else's change
        var current = File.Exists(Row.Change.FullPath) ? Checkpoint.Decode(File.ReadAllBytes(Row.Change.FullPath)) : "";
        if (!Same(current, _expected))
            return Loc.F("{0} changed after this turn; so as not to lose those changes, I'm not touching it. Look at its differences and undo it by hand.", Row.Change.RelPath);

        foreach (var i in hunks) _reverted[i] = true;
        if (AllReverted || _blocks.Length == 0)
        {
            Row.Change.Revert(); // exactly as it was (or deleted, if it was new)
            for (int i = 0; i < _reverted.Length; i++) _reverted[i] = true;
            Row.IsReverted = true;
            _expected = Row.Change.BeforeText;
            return null;
        }

        var text = Build();
        var bytes = (_bom ? Encoding.UTF8.GetPreamble() : []).Concat(new UTF8Encoding(false).GetBytes(text)).ToArray();
        File.WriteAllBytes(Row.Change.FullPath, bytes);
        _expected = text;
        return null;
    }

    /// <summary>The file with the undone chunks as they were before and the rest as the AI left them.</summary>
    private string Build()
    {
        var lines = new List<string>();
        int b = 0;
        for (int i = 0; i < _blocks.Length; i++)
        {
            var blk = _blocks[i];
            while (b < blk.InsertStartB) lines.Add(NewLines[b++]);
            if (_reverted[i]) lines.AddRange(_old.Skip(blk.DeleteStartA).Take(blk.DeleteCountA));
            else lines.AddRange(NewLines.Skip(blk.InsertStartB).Take(blk.InsertCountB));
            b = blk.InsertStartB + blk.InsertCountB;
        }
        while (b < NewLines.Length) lines.Add(NewLines[b++]);
        // If the diff gave a last empty line due to the final newline, don't duplicate it.
        if (_endsWithNewline && lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var text = string.Join(_newline, lines);
        return _endsWithNewline ? text + _newline : text;
    }

    private static bool Same(string a, string b) => a.ReplaceLineEndings("\n") == b.ReplaceLineEndings("\n");
}

public enum DecisionState { Pending, Accepted, Reverted, Partial }

/// <summary>A decision of the turn with its change chunks, to accept or undo it as a whole.</summary>
public sealed partial class DecisionGroup : ObservableObject
{
    public DecisionGroup(Explanation? e) => Explanation = e;

    /// <summary>null = «Other changes» (what no decision explains).</summary>
    public Explanation? Explanation { get; }
    public List<(FileHunks File, int Hunk)> Parts { get; } = [];

    public string Title => Explanation?.Title ?? Loc.T("Other changes");
    public string? Why => Explanation?.Reasoning;
    public bool HasWhy => !string.IsNullOrWhiteSpace(Why);
    public bool IsOther => Explanation is null;
    public Brush CategoryBrush => new SolidColorBrush(Explanation is null ? Color.FromRgb(0x8D, 0x9A, 0xB2) : Categories.Get(Explanation.Category).Color);
    public string CategoryLabel => Explanation is null ? Loc.T("Not explained") : Categories.Get(Explanation.Category).Label;

    /// <summary>The files it touches (to click them and see their diff).</summary>
    public ObservableCollection<ChangeRow> Files { get; } = [];
    public string Summary { get; private set; } = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPending), nameof(StateText))]
    public partial DecisionState State { get; set; }

    public bool IsPending => State is DecisionState.Pending;
    public string StateText => State switch
    {
        DecisionState.Accepted => Loc.T("Accepted"),
        DecisionState.Reverted => Loc.T("Undone@@f"),
        DecisionState.Partial => Loc.T("Partly undone"),
        _ => "",
    };

    internal void Add(FileHunks file, int hunk)
    {
        Parts.Add((file, hunk));
        if (!Files.Contains(file.Row)) Files.Add(file.Row);
    }

    internal void Finish()
    {
        int added = Parts.Sum(p => p.File.Added(p.Hunk)), removed = Parts.Sum(p => p.File.Removed(p.Hunk));
        Summary = $"{(Files.Count == 1 ? Loc.T("1 file") : Loc.F("{0} files", Files.Count))} · +{added} −{removed}";
    }

    /// <summary>Undoes this decision's chunks. Returns the errors (files that couldn't be touched).</summary>
    public List<string> Revert()
    {
        var errors = new List<string>();
        foreach (var byFile in Parts.GroupBy(p => p.File))
        {
            try
            {
                if (byFile.Key.Revert(byFile.Select(p => p.Hunk).ToList()) is { } err) errors.Add(err);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(Loc.F("Couldn't undo {0}: {1}", byFile.Key.Row.Change.RelPath, ex.Message));
            }
        }
        State = errors.Count == 0 ? DecisionState.Reverted : errors.Count < Parts.Select(p => p.File).Distinct().Count() ? DecisionState.Partial : State;
        return errors;
    }
}
