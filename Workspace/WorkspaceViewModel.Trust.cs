using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Boo.Ai;
using Boo.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Boo.Workspace;

/// <summary>An AI step in the changes card, with its «Go back to before this» button.</summary>
public sealed record StepRow(ChangeSet Set, Step Step, IReadOnlyList<Step> All);

/// <summary>A line of «what the AI can touch»: what (folders, commands…) and how.</summary>
public sealed record AccessItem(string What, string How, bool Warn = false);

/// <summary>
/// Everything can be undone, so it can be trusted:
/// - Per-step checkpoints: within each turn, every file the AI writes is a step you can go back to.
/// - Going back to before an old turn also undoes the later ones (in order), and it can always be redone.
/// - Stop really stops: the AI, its commands and whatever it started in this turn.
/// - Always in view: what the AI can touch (folders, files, commands, internet), depending on the AI and the mode.
/// </summary>
public sealed partial class WorkspaceViewModel
{
    private StepRecorder? _steps;

    // ───────────── Restricted mode (folders you haven't trusted, see ProjectTrust) ─────────────

    /// <summary>This project's folder isn't trusted: nothing of it runs on its own.</summary>
    public bool IsRestricted => !IsGeneralChat && !ProjectTrust.IsTrusted(Root);

    /// <summary>Raised (on the UI thread) when you trust this folder: the window turns git and the rest back on.</summary>
    public event Action? TrustGranted;

    private string RestrictedId => "restricted:" + Root;

    private void ReportRestricted()
    {
        Troubles.Report(new Trouble(RestrictedId,
            Loc.F("Restricted mode in {0}: you haven't trusted this folder, so BooSight runs nothing of it on its own (language help, Git, build on save, the project's formatters).", ProjectName),
            Loc.T("Trust this folder"), _ => { TrustFolder(); return Task.FromResult<string?>(null); }) { IsInfo = true });
        ProjectTrust.Trusted += OnFolderTrusted;
    }

    /// <summary>Trusts this project's folder (and what's inside it).</summary>
    public void TrustFolder() => ProjectTrust.Trust(Root);

    private void OnFolderTrusted(string folder)
    {
        if (!ProjectTrust.IsTrusted(Root)) return;
        ProjectTrust.Trusted -= OnFolderTrusted;
        Troubles.Resolve(RestrictedId);
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(IsRestricted));
            TrustGranted?.Invoke();
        });
    }
    private string _lastActivity = "";
    private DateTime _turnStartedAt;

    /// <summary>Starts recording the turn's steps (right after the initial snapshot).</summary>
    private void StartSteps(Checkpoint start, IReadOnlyList<string> extras)
    {
        _turnStartedAt = DateTime.Now;
        _lastActivity = "";
        try { _steps = new StepRecorder(start, Root, extras, () => _lastActivity); }
        catch (Exception ex) { BooLog.Error("turn steps", ex); _steps = null; }
    }

    private List<Step> FinishSteps()
    {
        var steps = _steps?.Finish() ?? [];
        _steps = null;
        return steps;
    }

    private void AttachSteps(ChangeSet set, List<Step> steps)
    {
        if (steps.Count < 2) return; // with a single step, «undo» already means going back to before it
        foreach (var s in steps) set.Steps.Add(new StepRow(set, s, steps));
        set.HasSteps = true;
    }

    // ───────────── Go back and redo ─────────────

    [RelayCommand]
    private void ToggleSteps(ChangeSet set) => set.ShowSteps = !set.ShowSteps;

    [RelayCommand]
    private void RestoreStep(StepRow row)
    {
        var paths = row.All.Where(s => s.Index >= row.Step.Index).Select(s => s.FullPath).ToList();
        var redo = RedoCard.Begin(Loc.F("You went back to before “{0}” ({1}).", row.Step.Text, row.Step.TimeText), paths);
        var problems = StepRecorder.RestoreBefore(row.All, row.Step.Index);
        FinishUndo(redo, problems, paths);
        foreach (var r in row.Set.Changes) if (r.Change.Before is { } b && SameAsDisk(r.Change.FullPath, b)) r.IsReverted = true;
    }

    [RelayCommand]
    private void Redo(RedoCard card)
    {
        if (card.IsDone) return;
        var skipped = card.Redo();
        if (skipped.Count > 0) Chat.Add(new ChatMessage(ChatRole.Error, Loc.F("I didn't redo {0}: they changed after going back.", string.Join(", ", skipped))));
        AfterFilesChanged(true);
        foreach (var d in Documents.Where(d => !d.IsDiff)) _ = AssignBaselineAsync(d);
    }

    /// <summary>After undoing: a notice of what wasn't touched, a card to redo and the editor up to date.</summary>
    private void FinishUndo(RedoCard redo, List<string> problems, IEnumerable<string> paths)
    {
        redo.Complete();
        foreach (var p in problems) Chat.Add(new ChatMessage(ChatRole.Error, p));
        if (redo.ChangedAnything) Chat.Add(redo);
        AfterFilesChanged(true);
        var set = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Documents.Where(d => !d.IsDiff && set.Contains(d.FullPath))) _ = AssignBaselineAsync(d);
    }

    /// <summary>
    /// «Undo all» on a turn that isn't the last: so the project isn't left half done, it also undoes the turns
    /// after it, newest to oldest. It warns first; it can always be redone.
    /// </summary>
    private bool RevertWithLaterTurns(ChangeSet set)
    {
        if (IsBusy) { Chat.Add(Transient(Loc.T("Wait for the AI to finish before undoing: otherwise its changes would mix with yours."))); return false; }
        var sets = Chat.OfType<ChangeSet>().Where(s => !s.IsHistory).ToList();
        int at = sets.IndexOf(set);
        var later = sets.Skip(at + 1).Where(s => s.Changes.Any(r => !r.IsReverted)).ToList();
        var paths = later.Append(set).SelectMany(s => s.Changes.Select(r => r.Change.FullPath)).ToList();
        if (later.Count > 0)
        {
            var owner = Application.Current.Windows.OfType<WorkspaceWindow>().FirstOrDefault(w => w.DataContext == this);
            var ok = Views.BooDialog.Confirm(owner, Loc.T("Go back to before this turn?"),
                Loc.F("{0} is also undone, so the project isn't left half-done.", later.Count == 1 ? Loc.T("the turn after it") : Loc.F("the {0} turns after it", later.Count)),
                Loc.T("Go back"), extra: Views.BooDialog.Note(Loc.T("If you change your mind, you can redo it with one click.")));
            if (!ok) return true; // cancelled: do nothing more
        }
        var redo = RedoCard.Begin(later.Count == 0 ? Loc.T("You undid this turn.") : Loc.F("You went back to before this turn ({0} turns undone).", later.Count + 1), paths);
        foreach (var s in Enumerable.Reverse(later).Append(set))
        {
            foreach (var row in s.Changes.Where(r => !r.IsReverted).ToList()) Revert(row);
            // Only «undone» if all its files really were undone (one changed afterwards stays as it was).
            foreach (var g in s.Decisions) g.State = g.Parts.All(pt => pt.File.Row.IsReverted) ? DecisionState.Reverted : DecisionState.Partial;
        }
        FinishUndo(redo, [], paths);
        return true;
    }

    private static bool SameAsDisk(string path, byte[] content)
    {
        try { return File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content); }
        catch (IOException) { return false; }
    }

    // ───────────── Really stop ─────────────

    /// <summary>Whatever the AI started in this turn and is still alive (a server, a watch…): it stops too.</summary>
    private async Task StopTurnProcessesAsync()
    {
        if (_turnStartedAt == default) return; // no turn has started yet: there's nothing «from this turn»
        var since = _turnStartedAt.AddSeconds(-2);
        var extras = ExtraFolders.ToList();
        List<BackgroundItem> stopped = [];
        await Task.Run(() =>
        {
            try
            {
                foreach (var item in BackgroundProcesses.Snapshot(Root, extras).Where(i => i.ByAgent && i.Started >= since))
                {
                    BackgroundProcesses.StopOne(item.Pid, Root, item.Started);
                    stopped.Add(item);
                }
            }
            catch (Exception ex) { BooLog.Error("stop the turn's processes", ex); }
        });
        if (stopped.Count > 0)
            Chat.Add(Transient(Loc.T("I also stopped what the AI started in this turn: ") +
                string.Join(", ", stopped.Select(s => Path.GetFileNameWithoutExtension(s.Name) + (s.Ports.Count > 0 ? $" (:{string.Join(", :", s.Ports)})" : ""))) + "."));
        await RefreshBackgroundAsync();
    }

    // ───────────── What the AI can touch ─────────────

    /// <summary>One line, always visible next to the chat.</summary>
    [ObservableProperty] public partial string AccessLine { get; set; } = "";
    [ObservableProperty] public partial bool AccessIsRisky { get; set; }
    public ObservableCollection<AccessItem> AccessDetails { get; } = [];
    /// <summary>What you said «always in this conversation» to.</summary>
    public ObservableCollection<string> AlwaysAllowedList { get; } = [];
    [ObservableProperty] public partial bool HasAlwaysAllowed { get; set; }

    public void RefreshAccess()
    {
        var mode = Mode?.Mode ?? PermissionMode.Edit;
        var kind = SelectedProvider?.Kind ?? "";
        // The type arrives already translated («Agent» in English): compare with both.
        bool agent = kind.StartsWith("Agente", StringComparison.Ordinal) || kind.StartsWith(Loc.T("Agent"), StringComparison.Ordinal);
        bool claude = IsClaudeCode;
        List<string> always;
        lock (_permGate) always = [.. _active.AlwaysAllowed];

        var folders = IsGeneralChat ? Loc.T("its own folder, without touching your projects")
            : ExtraFolders.Count == 0 ? ProjectName : Loc.F("{0} and {1} more folder{2}", ProjectName, ExtraFolders.Count, (ExtraFolders.Count == 1 ? "" : "s"));
        string files = mode == PermissionMode.ReadOnly ? Loc.T("read only") : Loc.T("read and edit");
        string commands = !agent ? Loc.T("can't")
            : mode == PermissionMode.ReadOnly ? "no"
            : mode == PermissionMode.Full ? Loc.T("without asking")
            : always.Contains("Bash") ? Loc.T("without asking (you allowed it)")
            : claude ? Loc.T("asks you first") : Loc.T("according to the AI itself");
        string web = !agent ? Loc.T("can't")
            : mode == PermissionMode.Full ? Loc.T("without asking")
            : always.Contains("WebFetch") || always.Contains("WebSearch") ? Loc.T("without asking (you allowed it)")
            : claude && mode == PermissionMode.Edit ? Loc.T("asks you first") : mode == PermissionMode.ReadOnly ? Loc.T("can read websites") : Loc.T("according to the AI itself");
        string outside = !agent ? Loc.T("can't (only the project folders)")
            : mode == PermissionMode.Full ? Loc.T("can touch anything your Windows user can reach")
            : mode == PermissionMode.ReadOnly ? Loc.T("read only, if it needs to")
            : claude ? Loc.T("asks you first") : Loc.T("according to the AI itself");

        AccessIsRisky = agent && mode == PermissionMode.Full;
        AccessLine = mode == PermissionMode.ReadOnly
            ? Loc.F("The AI only reads {0}: it changes nothing", folders)
            : IsGeneralChat && commands == web && !AccessIsRisky
                ? Loc.F("AI can {0} in its folder · Commands and internet: {1}", files, commands)
            : Loc.F("The AI can {0} in {1} · commands: {2} · internet: {3}", files, folders, commands, web);

        AccessDetails.Clear();
        AccessDetails.Add(new(Loc.T("Folders"), string.Join(", ", ExtraFolders.Select(f => Path.GetFileName(f.TrimEnd(Path.DirectorySeparatorChar))).Prepend(ProjectName))));
        AccessDetails.Add(new(Loc.T("Files"), files));
        AccessDetails.Add(new(Loc.T("Outside those folders"), outside, Warn: AccessIsRisky));
        AccessDetails.Add(new(Loc.T("Commands (build, tests, install…)"), commands, Warn: commands.StartsWith(Loc.T("without asking"), StringComparison.Ordinal)));
        AccessDetails.Add(new(Loc.T("Internet"), web));
        AccessDetails.Add(new(Loc.T("BooSight browser"), Loc.T("yes: see your app, reload, read the console")));

        AlwaysAllowedList.Clear();
        foreach (var a in always) AlwaysAllowedList.Add(a switch { "Bash" => Loc.T("Commands"), "WebFetch" => Loc.T("Read websites"), "WebSearch" => Loc.T("Search the internet"), _ => a });
        HasAlwaysAllowed = AlwaysAllowedList.Count > 0;
    }

    /// <summary>Removes an «always in this conversation»: next time it asks again.</summary>
    [RelayCommand]
    private void RevokeAlways(string label)
    {
        // The label arrives translated: compare with what was shown, not with the source text.
        var key = label == Loc.T("Commands") ? "Bash" : label == Loc.T("Read websites") ? "WebFetch" : label == Loc.T("Search the internet") ? "WebSearch" : label;
        lock (_permGate) _active.AlwaysAllowed.Remove(key);
        SaveSession();
        RefreshAccess();
        Chat.Add(Transient(Loc.F("“{0}” is no longer always allowed: next time it will ask you.", label)));
    }
}
