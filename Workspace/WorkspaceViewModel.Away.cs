using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using Boo.Ai;
using Boo.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boo.Workspace;

/// <summary>
/// Catching you up when you return. While you're away (BooSight behind another window or the PC untouched for a few minutes), BooSight notes
/// what happens: tasks finishing, tests failing, decisions and permissions waiting. When you return, a card in the chat
/// sums it up in a few lines, with buttons to go straight to whatever needs something from you.
/// And if a long task finishes while you're not looking, a Windows notification (except in focus mode).
/// </summary>
public sealed partial class WorkspaceViewModel
{
    /// <summary>A task (turn) that finished: for the «while you were away» summary.</summary>
    private sealed record TurnRecord(DateTimeOffset End, string Prompt, TimeSpan Took, int Files, bool Stopped, int? TestsFailed, ChangeSet? Set);

    private readonly List<TurnRecord> _turnLog = [];
    private readonly HashSet<string> _testCommands = [];
    /// <summary>Failed tests according to the turn's last test command (null = no tests were run).</summary>
    private int? _turnTestsFailed;

    private static readonly Regex TestCommand = new(@"\b(dotnet\s+test|npm\s+(?:run\s+)?test|pnpm\s+(?:run\s+)?test|yarn\s+test|npx\s+(?:jest|vitest|playwright\s+test)|jest|vitest|pytest|go\s+test|cargo\s+test|mvn\s+(?:\S+\s+)*test|gradle\w*\s+test|phpunit|rspec)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Failed = new(@"(?:Failed:\s*(?<n>\d+))|(?:(?<n>\d+)\s+(?:failed|failing|fallid))|(?:Tests?:\s*(?<n>\d+)\s+failed)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AllPassed = new(@"\bPassed!|\b0\s+failed\b|Failed:\s*0\b|\ball tests passed\b|\btests? passed\b|\bOK \(\d+ tests?\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Test commands and what they return: do they pass or fail?</summary>
    private void TrackTests(AgentEvent e)
    {
        switch (e)
        {
            case CommandStartedEvent s when TestCommand.IsMatch(s.Command):
                _testCommands.Add(s.Id);
                break;
            case CommandOutputEvent o when _testCommands.Contains(o.Id):
                var fails = Failed.Matches(o.Output).Select(m => int.Parse(m.Groups["n"].Value)).DefaultIfEmpty(-1).Max();
                if (fails > 0) _turnTestsFailed = fails;
                else if (fails == 0 || AllPassed.IsMatch(o.Output)) _turnTestsFailed = 0;
                break;
        }
    }

    private void StartTurnLog()
    {
        _testCommands.Clear();
        _turnTestsFailed = null;
    }

    /// <summary>When a turn ends: record it and, if it was long and you weren't looking, notify.</summary>
    private void EndTurnLog(string prompt, TimeSpan took, int files, bool stopped, ChangeSet? set)
    {
        var rec = new TurnRecord(DateTimeOffset.Now, prompt, took, files, stopped, _turnTestsFailed, set);
        _turnLog.Add(rec);
        if (_turnLog.Count > 200) _turnLog.RemoveAt(0);

        if (took < TimeSpan.FromMinutes(2)) return;
        var window = Application.Current.Windows.OfType<WorkspaceWindow>().FirstOrDefault(w => w.DataContext == this);
        bool watching = window is { IsActive: true } && IdleTime.Current < TimeSpan.FromSeconds(60);
        if (watching || !Attention.ShouldInterruptDone()) return;

        var parts = new List<string> { files == 0 ? Loc.T("no file changes") : files == 1 ? Loc.T("1 file changed") : Loc.F("{0} files changed", files) };
        if (rec.TestsFailed is > 0) parts.Add(rec.TestsFailed == 1 ? Loc.T("1 test fails") : Loc.F("{0} tests fail", rec.TestsFailed));
        else if (rec.TestsFailed == 0) parts.Add(Loc.T("tests pass"));
        int pending = set?.Decisions.Count(d => d.IsPending && !d.IsOther) ?? 0;
        if (pending > 0) parts.Add(pending == 1 ? Loc.T("1 decision is waiting for your approval") : Loc.F("{0} decisions are waiting for your approval", pending));
        SystemNotifier.ShowNotice(
            $"{(stopped ? Loc.T("Task stopped") : Loc.T("Task finished"))} · {ProjectName} · {Minutes(took)}",
            Short(prompt, 70) + "\n" + string.Join(" · ", parts),
            () => { window?.Show(); window?.Activate(); });
    }

    /// <summary>You're back: if something happened while you were away, a card with the summary at the end of the chat.</summary>
    public void ShowWhileAway(DateTimeOffset since)
    {
        var turns = _turnLog.Where(t => t.End >= since).ToList();
        var names = NamedRoots.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int explanations = _store.Items.Count(e => e.CreatedAt >= since && names.Contains(e.Project));
        var permission = Chat.OfType<PermissionCard>().LastOrDefault(p => p.IsPending);
        var question = Chat.OfType<QuestionCard>().LastOrDefault(q => q.IsPending);
        var review = Chat.OfType<ChangeSet>().LastOrDefault(s => !s.IsHistory && s.Decisions.Any(d => d.IsPending && !d.IsOther));
        int decisions = Chat.OfType<ChangeSet>().Where(s => !s.IsHistory).Sum(s => s.Decisions.Count(d => d.IsPending && !d.IsOther));

        var lines = new List<string>();
        int done = turns.Count(t => !t.Stopped), stopped = turns.Count(t => t.Stopped);
        if (done > 0) lines.Add(done == 1 ? Loc.F("1 task finished: «{0}»", Short(turns.Last(t => !t.Stopped).Prompt, 60)) : Loc.F("{0} tasks finished", done));
        if (stopped > 0) lines.Add(stopped == 1 ? Loc.T("1 task stopped before finishing") : Loc.F("{0} tasks stopped before finishing", stopped));
        if (IsBusy) lines.Add(Loc.T("The AI is still working on the last one"));
        var lastTests = turns.LastOrDefault(t => t.TestsFailed is not null)?.TestsFailed;
        if (lastTests is > 0) lines.Add(lastTests == 1 ? Loc.T("1 test fails") : Loc.F("{0} tests fail", lastTests));
        else if (lastTests == 0) lines.Add(Loc.T("Tests pass"));
        if (decisions > 0) lines.Add(decisions == 1 ? Loc.T("1 decision is waiting for your approval") : Loc.F("{0} decisions are waiting for your approval", decisions));
        if (permission is not null) lines.Add(Loc.T("The AI is waiting for your permission to continue"));
        else if (question is not null) lines.Add(Loc.T("The AI has asked you a question"));
        if (explanations > 0 && lines.Count < 5) lines.Add(explanations == 1 ? Loc.T("1 new explanation") : Loc.F("{0} new explanations", explanations));
        if (lines.Count == 0) return; // nothing happened: nothing to report

        foreach (var old in Chat.OfType<AwaySummary>().ToList()) Chat.Remove(old);
        var lastSet = turns.LastOrDefault(t => t.Set is not null)?.Set;
        Chat.Add(new AwaySummary
        {
            Heading = Loc.F("While you were away ({0})", Minutes(DateTimeOffset.Now - since)),
            Lines = [.. lines.Take(5)],
            Review = review,
            Diff = lastSet?.Changes.FirstOrDefault(r => !r.IsReverted),
            Waiting = (object?)permission ?? question,
            CanPhone = turns.Any(t => t.Set?.Changes.Any(r => IsFrontFile(r.Change.RelPath)) == true),
        });
    }

    /// <summary>Requested by the card: the window scrolls the chat to that item.</summary>
    public event Action<object>? ScrollToRequested;

    /// <summary>Scrolls the chat to that item and highlights it (the palette: «Go to the AI's last change»).</summary>
    public void ScrollTo(object item) => ScrollToRequested?.Invoke(item);
    /// <summary>Requested by the card: open the browser at phone size.</summary>
    public event Action? PhonePreviewRequested;

    [RelayCommand]
    private void AwayReview(AwaySummary s)
    {
        if (s.Review is null) return;
        s.Review.ShowFiles = false;
        ScrollToRequested?.Invoke(s.Review);
    }

    [RelayCommand]
    private void AwayDiff(AwaySummary s) { if (s.Diff is not null) ShowDiff(s.Diff); }

    [RelayCommand]
    private void AwayWaiting(AwaySummary s) { if (s.Waiting is not null) ScrollToRequested?.Invoke(s.Waiting); }

    [RelayCommand]
    private void AwayPhone(AwaySummary s) => PhonePreviewRequested?.Invoke();

    [RelayCommand]
    private void AwayDismiss(AwaySummary s) => Chat.Remove(s);

    private static bool IsFrontFile(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".html" or ".htm" or ".css" or ".scss" or ".less" or ".js" or ".jsx" or ".ts" or ".tsx" or ".vue" or ".svelte" or ".razor" or ".cshtml" or ".astro";

    private static string Minutes(TimeSpan t) =>
        t.TotalMinutes < 1 ? Loc.T("less than 1 min") : t.TotalHours < 1 ? Loc.F("{0} min", (int)t.TotalMinutes) : Loc.F("{0} h {1} min", (int)t.TotalHours, t.Minutes);

    private static string Short(string s, int max)
    {
        s = s.ReplaceLineEndings(" ").Trim();
        return s.Length <= max ? s : s[..max].TrimEnd() + Loc.T("…");
    }
}

/// <summary>«While you were away» chat card: the summary and buttons to what's waiting for you.</summary>
public sealed partial class AwaySummary : ObservableObject
{
    public string Heading { get; init; } = "";
    public List<string> Lines { get; init; } = [];
    public ChangeSet? Review { get; init; }
    public ChangeRow? Diff { get; init; }
    /// <summary>An unanswered permission or question from the AI.</summary>
    public object? Waiting { get; init; }
    public bool CanPhone { get; init; }
    public bool HasReview => Review is not null;
    public bool HasDiff => Diff is not null;
    public bool HasWaiting => Waiting is not null;
    public string WaitingLabel => Waiting is PermissionCard ? Loc.T("See the permission") : Loc.T("See the question");
}

/// <summary>How long the PC has gone without you touching the keyboard or mouse.</summary>
public static class IdleTime
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    public static TimeSpan Current
    {
        get
        {
            var info = new LASTINPUTINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
            return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
        }
    }
}
