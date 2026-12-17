using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Boo.Ai;
using Boo.Services;
using Boo.Workspace.Completion;
using Boo.Workspace.Lsp;

namespace Boo.Workspace;

/// <summary>
/// A project open in BooSight: file tree, tabbed editor and chat with an AI.
/// Before each turn a snapshot of the project is taken (Checkpoint) to be able to show
/// and undo exactly what the AI changed.
/// </summary>
public sealed partial class WorkspaceViewModel : ObservableObject, IPermissionHost
{
    private readonly SettingsStore _settings;
    private readonly ExplanationStore _store;
    private IAiProvider? _provider;
    private CancellationTokenSource? _cts;

    /// <summary>When the project started opening (Perf.Now), to measure how long it takes to show.</summary>
    public long OpenedAt { get; } = Services.Perf.Now;

    public WorkspaceViewModel(string root, SettingsStore settings, ExplanationStore store)
    {
        Root = Path.GetFullPath(root);
        IsGeneralChat = IsChatRoot(Root);
        ProjectName = IsGeneralChat ? Loc.T("Chat with the AI") : new DirectoryInfo(Root).Name;
        _settings = settings;
        _store = store;
        ExtraFolders.CollectionChanged += (_, _) => RefreshAccess();
        Input = "";
        Mode = Permissions[0];
        IncludeContext = true;
        if (!IsGeneralChat) UsageToday.ProjectOpened(Root);
        var saved = WorkspaceSessionStore.Load(Root);
        // A workspace (boo-espacio.json): its projects are tree roots; its own folder (the map) shows collapsed.
        IsSpace = ProjectSpace.IsSpace(Root);
        if (IsSpace)
        {
            foreach (var f in ProjectSpace.Folders(Root)) ExtraFolders.Add(f);
            foreach (var missing in ProjectSpace.MissingFolders(Root))
                Troubles.Report(new Trouble("workspace-missing:" + missing,
                    Loc.F("Can't find {0} ({1}): it stays in the space and will show up again when it's available.", Path.GetFileName(missing), missing)) { IsInfo = true });
            _collapsedRoots.Add(Root);
        }
        ReloadTree();
        RefreshBooStatus();
        LoadTasks();
        if (!IsGeneralChat && !ProjectTrust.IsTrusted(Root)) ReportRestricted();
        _ = RefreshCodeTodosAsync();

        // Autocompletion: the project's language servers and names for basic mode.
        Lsp = new LspManager(Root);
        Words = new ProjectWords(Root);
        Documents.CollectionChanged += OnDocumentsChanged;
        PendingImages.CollectionChanged += (_, _) => SendCommand.NotifyCanExecuteChanged(); // you can send just an image
        BackgroundProcesses.Changed += OnBackgroundChanged;
        _backgroundPoll.Tick += (_, _) =>
        {
            _ = RefreshBackgroundAsync();
            // Language servers unused for 10 min: to sleep (they wake when you type again).
            if (Lsp.ShouldSleep && !IsBusy) _ = Lsp.SleepAsync();
        };
        _backgroundPoll.Start();
        _ = RefreshBackgroundAsync();

        if (!RestoreSession(saved))
            Chat.Add(Transient(Loc.T("Pick an AI above and ask it whatever you want about this project.")));
        // The restored tabs opened before the chat: now we know what the AI changed in each one.
        foreach (var d in Documents.Where(d => !d.IsDiff)) _ = AssignBaselineAsync(d);
        _ready = true;
    }

    // ───────────────────────── Change marks in the editor ─────────────────────────

    /// <summary>
    /// What to compare an open file with to mark its changes (green/red): how it was before the last AI turn
    /// that touched it (if it's in the chat) or, otherwise, how it is at git's last commit.
    /// </summary>
    private Task AssignBaselineAsync(EditorDocument doc)
    {
        // The editor marks are only what the AI did in this conversation that you haven't marked as seen yet.
        // Your uncommitted work, or other days' conversations, isn't painted: that's what «See changes» is for.
        var ai = FindAiMarks(doc.FullPath);
        doc.MarksKey = ai?.Key;
        doc.BaselineAfter = ai?.After; // before Baseline: when Baseline changes it already repaints with both
        // A file the AI created isn't painted entirely green: that says nothing. The status bar says it.
        doc.Baseline = ai is { IsNew: false } ? ai.Before : null;
        doc.BaselineLabel = ai is null ? null : ai.IsNew ? Loc.T("new from the AI, not reviewed") : Loc.T("AI changes not reviewed");
        return Task.CompletedTask;
    }

    private sealed record AiMarks(string Before, string After, bool IsNew, string Key);

    /// <summary>The changes «Seen» has already removed from the editor (turn + file).</summary>
    private readonly HashSet<string> _seenMarks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The last AI turn in this conversation that touched the file, if it hasn't been undone or marked seen.
    /// From another day's conversation, only if the file is still exactly as the AI left it.
    /// </summary>
    private AiMarks? FindAiMarks(string fullPath)
    {
        var hit = Chat.OfType<ChangeSet>().Reverse()
            .SelectMany(s => s.Changes.Where(r => !r.IsReverted).Select(r => (Set: s, r.Change)))
            .FirstOrDefault(x => string.Equals(x.Change.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (hit.Change is not { } change || change.Kind == ChangeKind.Deleted) return null;
        if (change.After is not { Length: > 0 }) return null; // no snapshot of how it left it: your changes can't be separated
        if (hit.Set.IsHistory && change.ChangedSince()) return null;
        var key = $"{hit.Set.Id ?? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(hit.Set).ToString()}|{fullPath}";
        if (_seenMarks.Contains(key)) return null;
        return new AiMarks(change.BeforeText, change.AfterText, change.Kind == ChangeKind.Added, key);
    }

    /// <summary>«Seen»: removes the AI's marks for this file from the editor (the changes stay in the chat card).</summary>
    [RelayCommand]
    private void MarkChangesSeen(EditorDocument? doc)
    {
        doc ??= ActiveDocument;
        if (doc?.MarksKey is not { } key) return;
        _seenMarks.Add(key);
        _ = AssignBaselineAsync(doc);
    }

    /// <summary>Chooses again what to compare with in every tab (on switching conversation, reloading…).</summary>
    private void RefreshBaselines()
    {
        foreach (var d in Documents.Where(d => !d.IsDiff)) _ = AssignBaselineAsync(d);
    }

    /// <summary>
    /// How a file was before the AI's latest changes, how the AI left it (to mark only its part) and
    /// relative to what. (null, null, null) if there's nothing to mark.
    /// </summary>
    private async Task<(string? Text, string? After, string? Label)> FindBaselineAsync(string fullPath)
    {
        // 1) The AI changed it in this conversation (the most recent turn not undone).
        var hit = Chat.OfType<ChangeSet>().Reverse()
            .SelectMany(s => s.Changes.Where(r => !r.IsReverted).Select(r => (Set: s, r.Change)))
            .FirstOrDefault(x => string.Equals(x.Change.FullPath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (hit.Change is { } change)
        {
            // From another day's conversation and touched afterwards: it's yours now, not marked as the AI's.
            if (hit.Set.IsHistory && change.ChangedSince()) return (null, null, null);
            // No snapshot of how it left it (very old changes): better no marks than marking your work.
            if (change.After is not { Length: > 0 } && change.Kind != ChangeKind.Deleted) return (null, null, null);
            return (change.BeforeText, change.AfterText, Loc.T("AI changes"));
        }

        // 2) Claude Code edited it in this same session and nobody touched it since: the copy from before editing.
        var session = _active.Provider == "Claude Code" ? _active.ProviderState : _active.OtherAgents.GetValueOrDefault("Claude Code")?.State;
        var claude = await Task.Run(() => Ai.ClaudeFileHistory.Before(Root, fullPath, session));
        if (claude is not null)
        {
            var now = File.Exists(fullPath) ? Checkpoint.Decode(await File.ReadAllBytesAsync(fullPath)) : "";
            return (claude, now, Loc.T("Claude Code's last change"));
        }

        // 3) Otherwise, what's uncommitted relative to the last commit.
        var root = RootOf(fullPath) ?? Root;
        var (git, label) = await Task.Run(() => GitBaseline(fullPath, root));
        return (git, null, label);
    }

    /// <summary>
    /// Opens a file's change view: the whole file with deletions in red and additions in green, in place.
    /// If there was already a view of that file, it's replaced. Returns false if there's nothing to compare with.
    /// </summary>
    private async Task<bool> ShowChangesAsync(string fullPath, string? currentText = null)
    {
        var (before, _, label) = await FindBaselineAsync(fullPath);
        if (before is null) return false;
        var after = currentText ?? (File.Exists(fullPath) ? Checkpoint.Decode(await File.ReadAllBytesAsync(fullPath)) : "");
        var rel = Path.GetRelativePath(Root, fullPath);
        foreach (var old in Documents.Where(d => d.IsDiff && string.Equals(d.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)).ToList())
            Documents.Remove(old);
        OpenTab(EditorDocument.OpenDiffText(fullPath, rel, before, after, $"{rel.Replace('\\', '/')} · {label}"));
        return true;
    }

    /// <summary>A file's changes in a specific commit (from the git map).</summary>
    public void ShowTextDiff(string fullPath, string before, string after, string label)
    {
        foreach (var old in Documents.Where(d => d.IsDiff && string.Equals(d.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)).ToList())
            Documents.Remove(old);
        var rel = Path.GetRelativePath(Root, fullPath);
        OpenTab(EditorDocument.OpenDiffText(fullPath, rel, before, after, $"{rel.Replace('\\', '/')} · {label}"));
    }

    /// <summary>From the editor: see the open file's changes (including what you've typed).</summary>
    [RelayCommand]
    private async Task ShowEditorChanges()
    {
        if (ActiveDocument is not { IsDiff: false, Document: { } text } doc) return;
        if (!await ShowChangesAsync(doc.FullPath, text.Text))
            Chat.Add(Transient(Loc.F("Nothing to compare {0} with: the AI hasn't changed it and it isn't in git.", doc.FileName)));
    }

    private (string? Text, string? Label) GitBaseline(string fullPath, string root)
    {
        if (!Services.ProjectTrust.IsTrusted(root) || Ai.ProcessRunner.FindOnPath("git") is not { } git) return (null, null);
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        var (exit, output) = RunGit(git, ["show", $"HEAD:./{rel}"], root);
        if (exit == 0) return (output, Loc.T("changes since the last commit"));
        // Not in the last commit (a new file, yours or anyone's): no marks, instead of painting it all green.
        return (null, null);
    }

    private (int Exit, string Output) RunGit(string git, IEnumerable<string> args, string? cwd = null)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(git)
            {
                WorkingDirectory = cwd ?? Root, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            foreach (var a in (string[])["-c", "core.fsmonitor=false", .. args]) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { } return (-1, ""); }
            return (p.ExitCode, output.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, ""); }
    }

    // While building (and restoring the session) nothing is saved: it would overwrite what was saved with a half state.
    private readonly bool _ready;

    // ───────────────────────── Autocompletion ─────────────────────────

    public LspManager Lsp { get; }
    public ProjectWords Words { get; }

    /// <summary>Keeps the language servers up to date with the open files (open, changes, close).</summary>
    private void OnDocumentsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        LabelDocuments();
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move) return; // it only moved (pin)
        foreach (var d in e.OldItems?.OfType<EditorDocument>() ?? [])
            if (!d.IsDiff && !Documents.Any(o => !o.IsDiff && o.FullPath == d.FullPath)) _ = Lsp.CloseAsync(d.FullPath);

        foreach (var d in e.NewItems?.OfType<EditorDocument>() ?? [])
            if (!d.IsDiff && d.Document is { } text)
            {
                var path = d.FullPath;
                void CheckSyntax() => Lsp.CheckSyntax(path, () => text.Text);
                CheckSyntax();
                text.TextChanged += (_, _) =>
                {
                    Lsp.Changed(path);
                    CheckSyntax();
                };
                OpenInLsp(d);
                if (_ready) _ = AssignBaselineAsync(d);
            }
    }

    private void OpenInLsp(EditorDocument d)
    {
        if (d.Document is not { } text || Languages.Detect(d.FullPath) is not { } lang || !Lsp.IsInstalled(lang) && !Lsp.HasCompanions(lang)) return;
        if (Lsp.IsOpen(d.FullPath)) return;
        _ = Lsp.OpenAsync(d.FullPath, lang, () => text.Text);
    }

    /// <summary>After installing a server: open in it the files of that language that were already open.</summary>
    public void OpenInLsp(LanguageInfo lang)
    {
        // All the ones the same server handles (TypeScript also serves JavaScript, clangd C and C++…).
        var server = LanguageServers.For(lang.Id);
        foreach (var d in Documents.Where(d => !d.IsDiff && Languages.Detect(d.FullPath) is { } l && LanguageServers.For(l.Id) == server))
            OpenInLsp(d);
    }

    // ───────────────────────── Saved session and history ─────────────────────────

    private bool _turnFailed;

    // All the project's conversations; the active one is the one shown in the chat.
    private List<Conversation> _conversations = [];
    private Conversation _active = new();

    // Notices that aren't part of the conversation (not saved).
    private readonly HashSet<ChatMessage> _transient = [];

    /// <summary>Previous conversations for the history button (most recent first).</summary>
    public ObservableCollection<HistoryItem> History { get; } = [];

    [ObservableProperty] public partial bool IsHistoryOpen { get; set; }

    private bool _turnDone; // the AI gave its final answer in this turn

    private ChatMessage Transient(string text)
    {
        var m = new ChatMessage(ChatRole.Info, text);
        _transient.Add(m);
        return m;
    }

    /// <summary>Restores the conversations, permissions and tabs from last time. False if there's no conversation to show.</summary>
    private bool RestoreSession(WorkspaceSessionData? saved)
    {
        if (saved is null) return false;

        _conversations = saved.Conversations;
        if (Permissions.FirstOrDefault(p => p.Mode.ToString() == saved.Mode) is { } mode) Mode = mode;

        foreach (var path in saved.OpenFiles.Where(File.Exists))
        {
            try
            {
                var doc = EditorDocument.OpenFile(Root, path);
                doc.IsPinned = saved.PinnedFiles.Contains(path, StringComparer.OrdinalIgnoreCase);
                Documents.Add(doc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* ya no se puede abrir */ }
        }
        ActiveDocument = Documents.FirstOrDefault(d => string.Equals(d.FullPath, saved.ActiveFile, StringComparison.OrdinalIgnoreCase))
                         ?? Documents.FirstOrDefault();

        // If «New chat» was clicked last time, carry on in an empty chat; the earlier ones stay in the history.
        var active = _conversations.FirstOrDefault(c => c.Id == saved.ActiveConversationId);
        if (active is not null) ShowConversation(active);
        RefreshHistory();
        return active is { HasUserMessages: true };
    }

    /// <summary>Shows a saved conversation and prepares its AI to continue where it left off.</summary>
    private void ShowConversation(Conversation c)
    {
        _active = c;
        ForgetPromptExtras();
        RefreshAccess();
        Chat.Clear();
        _transient.Clear();
        foreach (var m in c.Messages)
        {
            var role = Enum.TryParse<ChatRole>(m.Role, out var r) ? r : ChatRole.Info;
            if (m.Role == "Summary") { if (TurnSummary.FromJson(m.Text) is { } sum) Chat.Add(sum); continue; }
            if (role == ChatRole.Activity) { AddActivity(m.Text); continue; }
            if (role == ChatRole.Info && m.Text.StartsWith(ActivityGroup.ChangedFilesPrefix, StringComparison.Ordinal))
            {
                // With saved changes, the full card (diffs can be viewed); otherwise, the collapsible list.
                if (m.ChangeSet is { } id && ChangeStore.Load(id, Root) is { Count: > 0 } saved)
                {
                    var set = LabelChanges(new ChangeSet(saved) { Id = id, IsHistory = true });
                    foreach (var row in set.Changes)
                        row.IsReverted = m.Text.Contains($"{row.Change.RelPath.Replace('\\', '/')} ({row.Change.Summary}, deshecho)", StringComparison.Ordinal);
                    Chat.Add(set);
                }
                else Chat.Add(ActivityGroup.FromChangedFiles(m.Text));
                continue;
            }
            Chat.Add(new ChatMessage(role, m.Text) { Turn = m.Turn, Agent = m.Agent, Images = m.Images?.Where(File.Exists).ToList() ?? [] });
        }
        if (c.HasUserMessages)
            Chat.Add(new ChatDivider(Loc.F("Conversation from {0:MM/dd HH:mm}", c.UpdatedAt.ToLocalTime()) +
                                     (c.Provider is null ? "" : $" · {c.Provider}"), c.HandoffAfter != null ? Loc.T("Sending will share recent chat messages.") : Loc.T("Type to continue it")));

        DropProvider();
        _lastTurn = null;
        if (c.Provider is not null && Providers.FirstOrDefault(p => p.Name == c.Provider) is { } p && SelectedProvider != p)
            SelectedProvider = p;
        if (SelectedProvider is { } selected && c.Provider != selected.Name) SwitchAgent(selected);
        if (_ready) RefreshBaselines(); // the marks belong to the conversation in front of you
    }

    /// <summary>Saves the active conversation (and the rest of the history), the permissions and the open tabs.</summary>
    public void SaveSession()
    {
        var messages = new List<SavedMessage>();
        foreach (var item in Chat)
        {
            switch (item)
            {
                case ChatMessage m when !_transient.Contains(m):
                    messages.Add(new SavedMessage(m.Role.ToString(), m.Text, m.Images.Count > 0 ? m.Images.ToList() : null, Turn: m.Turn, Agent: m.Agent));
                    break;
                case ActivityGroup { SavedInfo: { } info }:
                    messages.Add(new SavedMessage(nameof(ChatRole.Info), info));
                    break;
                case ActivityGroup g:
                    foreach (var text in g.Items) messages.Add(new SavedMessage(nameof(ChatRole.Activity), text));
                    break;
                case ChangeSet set:
                    // Text summary (in case the saved changes are gone) and the id to see their diffs again.
                    messages.Add(new SavedMessage(nameof(ChatRole.Info), ActivityGroup.ChangedFilesPrefix + string.Join(", ",
                        set.Changes.Select(c => $"{c.Change.RelPath.Replace('\\', '/')} ({c.Change.Summary}{(c.IsReverted ? ", deshecho" : "")})")),
                        ChangeSet: set.Id));
                    break;
                case PermissionCard p when !p.IsPending:
                    messages.Add(new SavedMessage(nameof(ChatRole.Activity), $"{p.Title}: {p.Subject} — {p.Result}"));
                    break;
                case TurnSummary sum:
                    messages.Add(new SavedMessage("Summary", sum.ToJson()));
                    break;
                case QuestionCard q when !q.IsPending:
                    messages.Add(new SavedMessage(nameof(ChatRole.Activity), $"{q.Title}. {q.Result?.Replace("\n", " · ")}"));
                    break;
            }
        }

        bool changed = messages.Count != _active.Messages.Count;
        _active.Messages = messages.TakeLast(WorkspaceSessionStore.MaxMessages).ToList();
        _active.Title = Conversation.TitleFrom(_active.Messages);
        if (_provider != null) _active.ProviderState = _provider.SaveState();
        if (changed) _active.UpdatedAt = DateTimeOffset.Now;

        if (_active.HasUserMessages && !_conversations.Contains(_active)) _conversations.Add(_active);
        _conversations = _conversations
            .Where(c => c.HasUserMessages)
            .OrderByDescending(c => c.UpdatedAt)
            .Take(WorkspaceSessionStore.MaxConversations)
            .ToList();

        WorkspaceSessionStore.Save(new WorkspaceSessionData
        {
            Root = Root,
            SavedAt = DateTimeOffset.Now,
            Mode = Mode.Mode.ToString(),
            OpenFiles = Documents.Where(d => !d.IsDiff).Select(d => d.FullPath).ToList(),
            ActiveFile = ActiveDocument is { IsDiff: false } a ? a.FullPath : null,
            PinnedFiles = Documents.Where(d => d is { IsDiff: false, IsPinned: true }).Select(d => d.FullPath).ToList(),
            Conversations = _conversations,
            ActiveConversationId = _active.Id,
        });
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        History.Clear();
        foreach (var c in _conversations.OrderByDescending(c => c.UpdatedAt))
            History.Add(new HistoryItem(c.Id, c.Title, When(c.UpdatedAt), c.Provider ?? "", c == _active));

        static string When(DateTimeOffset t)
        {
            var local = t.ToLocalTime();
            return local.Date == DateTime.Today ? Loc.F("today {0:HH:mm}", local)
                 : local.Date == DateTime.Today.AddDays(-1) ? Loc.F("yesterday {0:HH:mm}", local)
                 : local.ToString(Loc.T("MM/dd HH:mm"));
        }
    }

    [RelayCommand]
    private void OpenConversation(HistoryItem? item)
    {
        IsHistoryOpen = false;
        if (item is not null && IsBusy) { Chat.Add(Transient(Loc.T("Wait until the AI finishes (or press Stop) to switch conversations."))); return; }
        if (item is null || item.Id == _active.Id) return;
        if (_conversations.FirstOrDefault(c => c.Id == item.Id) is not { } target) return;

        SaveSession();
        ShowConversation(target);
        SaveSession();
    }

    [RelayCommand]
    private void DeleteConversation(HistoryItem? item)
    {
        if (item is not null && IsBusy) { IsHistoryOpen = false; Chat.Add(Transient(Loc.T("Wait until the AI finishes (or press Stop) to delete conversations."))); return; }
        if (item is null) return;
        if (!Views.BooDialog.Confirm(null, Loc.T("Delete this conversation?"), Loc.F("“{0}” is removed from the history and can't be recovered.", item.Title),
                Loc.T("Delete"), danger: true)) return;

        _conversations.RemoveAll(c => c.Id == item.Id);
        if (item.Id == _active.Id) StartNewConversation(Loc.T("Conversation deleted. You're starting a new one."));
        SaveSession();
    }

    /// <summary>Starts an empty conversation with the chosen AI. The previous one is already saved in the history.</summary>
    private void StartNewConversation(string notice)
    {
        _active = new Conversation { Provider = SelectedProvider?.Name };
        ForgetPromptExtras();
        RefreshAccess();
        DropProvider();
        _lastTurn = null;
        Chat.Clear();
        _transient.Clear();
        Chat.Add(Transient(notice));
        if (_ready) RefreshBaselines(); // new conversation: no marks from the previous one
    }

    partial void OnModeChanged(PermissionOption value)
    {
        RefreshAccess();
        OnPropertyChanged(nameof(ModelButtonText));
        OnPropertyChanged(nameof(ModelButtonTip));
        SaveSessionIfReady();
    }

    private void SaveSessionIfReady()
    {
        if (_ready) SaveSession();
    }

    public string Root { get; }

    /// <summary>
    /// The Home chat, with no project: the same window, chat only. It works in a BooSight folder of its own
    /// (%LocalAppData%\BooSight\chat), empty, so the AI has somewhere to be without touching any of your projects.
    /// </summary>
    public bool IsGeneralChat { get; }

    public static string ChatRoot => global::Boo.Services.AppPaths.In("chat");

    public static bool IsChatRoot(string folder) =>
        string.Equals(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(ChatRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    /// <summary>BooSight's explanations: the editor uses them for the «blame of the why».</summary>
    public ExplanationStore Store => _store;
    public string ProjectName { get; }
    public SettingsStore Settings => _settings;
    public ObservableCollection<FileNode> Tree { get; } = [];
    public ObservableCollection<EditorDocument> Documents { get; } = [];
    public ObservableCollection<object> Chat { get; } = [];
    public ObservableCollection<ProviderOption> Providers { get; } = [];

    public IReadOnlyList<PermissionOption> Permissions { get; } =
    [
        new(PermissionMode.Edit, Loc.T("Edit"), Loc.T("Edits files without asking; to run commands it asks for your permission here."), "M21.17,6.81 A2.82,2.82 0 0 0 17.19,2.83 L3.84,16.17 A2,2 0 0 0 3.34,17 L2.02,21.35 A0.5,0.5 0 0 0 2.65,21.97 L7,20.66 A2,2 0 0 0 7.83,20.16 Z M15,5 L19,9"),
        new(PermissionMode.ReadOnly, Loc.T("Read-only"), Loc.T("Looks at the code and suggests, but changes nothing."), "M2.06,12.35 A1,1 0 0 1 2.06,11.65 A10.75,10.75 0 0 1 21.94,11.65 A1,1 0 0 1 21.94,12.35 A10.75,10.75 0 0 1 2.06,12.35 Z M15,12 A3,3 0 1 1 9,12 A3,3 0 1 1 15,12 Z"),
        new(PermissionMode.Full, Loc.T("Everything"), Loc.T("Edits and runs commands (build, tests…) without asking anything. Careful."), "M4,14 A1,1 0 0 1 3.22,12.37 L13.12,2.17 A0.5,0.5 0 0 1 13.98,2.63 L12.06,8.65 A1,1 0 0 0 13,10 L20,10 A1,1 0 0 1 20.78,11.63 L10.88,21.83 A0.5,0.5 0 0 1 10.02,21.37 L11.94,15.35 A1,1 0 0 0 11,14 Z"),
    ];

    /// <summary>Set by the window: returns the editor's selection (lines and text) if there is one.</summary>
    public Func<(int FromLine, int ToLine, string Text)?>? GetSelection { get; set; }

    [ObservableProperty] public partial EditorDocument? ActiveDocument { get; set; }
    [ObservableProperty] public partial PermissionOption Mode { get; set; }
    [ObservableProperty] public partial bool IncludeContext { get; set; }
    [ObservableProperty] public partial bool IsConnectedToBoo { get; set; }
    [ObservableProperty] public partial bool IsLoadingProviders { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial ProviderOption? SelectedProvider { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string Input { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(StopCommand))]
    public partial bool IsBusy { get; set; }

    public bool HasUnsavedChanges => Documents.Any(d => d.IsDirty);

    /// <summary>You use Ollama and it's off: notify and offer to start it (then reload the list).</summary>
    private async Task CheckOllamaAsync()
    {
        try { if (await Doctor.CheckOllamaAsync(_settings.Current, LoadProvidersAsync) is { } t) Troubles.Report(t); }
        catch (Exception ex) { BooLog.Error("comprobar Ollama", ex); }
    }

    public async Task LoadProvidersAsync()
    {
        IsLoadingProviders = true;
        // If there's no chosen one and none from the conversation: the one you used last in any project.
        var previous = SelectedProvider?.Name ?? _active.Provider ?? _settings.Current.FavoriteProvider;
        // Reloading the list (when closing «Agents…», when starting Ollama) mustn't cut the ongoing conversation:
        // if the AI is still the same, its session is kept.
        _reloadingProviders = true;
        try
        {
            Providers.Clear();
            foreach (var p in await ProviderCatalog.DiscoverAsync(_settings, _store)) Providers.Add(p);
            SelectedProvider = Providers.FirstOrDefault(p => p.Name == previous) ?? Providers.FirstOrDefault();
        }
        finally { _reloadingProviders = false; IsLoadingProviders = false; }
        if (SelectedProvider is { } selected) SwitchAgent(selected);

        if (Providers.Count == 0)
            Chat.Add(new ChatMessage(ChatRole.Error,
                Loc.T("There's no AI on your PC yet. Press “Agents…” to install one (Claude Code, Codex, Gemini…) and sign in, “APIs…” to use an API key, or “Models for your PC” to install one for free, with no account.")));

        _ = RefreshUsageAsync();
        _ = CheckOllamaAsync();
        if (!_usageTimer.IsEnabled) // LoadProvidersAsync may be called again (when adding agents): a single timer
        {
            _usageTimer.Tick += (_, _) => _ = RefreshUsageAsync();
            _usageTimer.Start();
        }
    }

    // ───────────────────────── Subscription: how much is left (line under the chat box) ─────────────────────────

    // Every 15 minutes, and also when each Claude answer ends.
    private readonly DispatcherTimer _usageTimer = new() { Interval = TimeSpan.FromMinutes(15) };

    // The last reading, shared between windows: with several projects open it isn't asked several times in a row.
    private static (DateTime At, IReadOnlyList<UsageLimit> Limits)? _lastUsage;
    private static Task<IReadOnlyList<UsageLimit>?>? _usageFetch;

    /// <summary>«Week 11% · Fable 6% · resets on Nov 25 at 10:59». Null = the line isn't shown.</summary>
    [ObservableProperty] public partial string? UsageText { get; set; }

    /// <summary>The most used limit, from 0 to 100 (the little bar).</summary>
    [ObservableProperty] public partial double UsagePercent { get; set; }

    /// <summary>"ok" (under 70%), "warn" (70–89%) or "high" (90% or more): the little bar's colour.</summary>
    [ObservableProperty] public partial string UsageLevel { get; set; } = "ok";

    /// <summary>The detail, one line per limit, for the tooltip.</summary>
    [ObservableProperty] public partial string? UsageDetail { get; set; }

    partial void OnSelectedProviderChanged(ProviderOption? value)
    {
        // Your favourite agent is the last one you chose: the one that shows when opening another project.
        if (!IsLoadingProviders && _ready && value is not null && value.Name != _settings.Current.FavoriteProvider)
        {
            var s = _settings.Current.Copy();
            s.FavoriteProvider = value.Name;
            _settings.Save(s);
        }
        RefreshAccess();
        _ = RefreshUsageAsync();
        RefreshModelChoices();
    }

    // ───────────────────────── Model and effort (next to «Permissions») ─────────────────────────



    private static IReadOnlyList<ChoiceOption> ReadCodexModels()
    {
        var options = new List<ChoiceOption> { new(null, Loc.T("Default"), Loc.T("Use the model configured in Codex")) };
        var home = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        try
        {
            using var cache = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(home, "models_cache.json")));
            if (cache.RootElement.TryGetProperty("models", out var models))
                foreach (var model in models.EnumerateArray())
                {
                    if (!model.TryGetProperty("visibility", out var visibility) || visibility.GetString() != "list") continue;
                    var id = model.GetProperty("slug").GetString();
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var label = model.TryGetProperty("display_name", out var name) ? name.GetString() : null;
                    options.Add(new(id, string.IsNullOrWhiteSpace(label) ? id : label, id));
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                  or InvalidOperationException or KeyNotFoundException)
        {
            // Codex may not have generated the cache yet.
        }
        return options;
    }

    private static readonly IReadOnlyList<ChoiceOption> ClaudeModels =
    [
        new(null, Loc.T("Default"), Loc.T("The model your Claude account has chosen")),
        new("fable", Loc.T("Fable"), Loc.T("The most capable: for the hardest things (uses more)")),
        new("opus", Loc.T("Opus"), Loc.T("Very capable for complex tasks")),
        new("sonnet", Loc.T("Sonnet"), Loc.T("Balanced: fast and capable, for everyday work")),
        new("haiku", Loc.T("Haiku"), Loc.T("The fastest and the one that uses the least, for simple things")),
    ];

    private static readonly IReadOnlyList<ChoiceOption> ClaudeEfforts =
    [
        new(null, Loc.T("Auto"), Loc.T("The AI decides depending on the task")),
        new("low", Loc.T("Low"), Loc.T("Thinks little: faster and uses less")),
        new("medium", Loc.T("Medium"), Loc.T("A middle ground")),
        new("high", Loc.T("High"), Loc.T("Thinks more before acting")),
        new("xhigh", Loc.T("Very high"), Loc.T("For hard problems (slower, uses more)")),
        new("max", Loc.T("Maximum"), Loc.T("Everything it can think (the slowest and the one that uses the most)")),
    ];

    private static readonly IReadOnlyList<ChoiceOption> CodexEfforts = [.. ClaudeEfforts.Take(4)];

    /// <summary>Models that can be chosen with the current AI (empty = the dropdown isn't shown).</summary>
    public IReadOnlyList<ChoiceOption> ModelOptions { get; private set; } = [];
    public bool CanAddModel => SelectedProvider?.AllowCustomModel == true;
    private string[] _discoveredModels = [];
    private int _modelVersion;

    private void RefreshModelChoices()
    {
        _discoveredModels = [];
        int version = ++_modelVersion;
        RestoreChoices();
        if (SelectedProvider?.DiscoverModels is { } discover) _ = DiscoverAsync(discover);

        async Task DiscoverAsync(Func<string, Task<string[]>> discover)
        {
            string[] ids;
            try { ids = await Task.Run(() => discover(Root)); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException) { return; }
            if (version != _modelVersion || ids.Length == 0) return;
            _discoveredModels = ids;
            RestoreChoices();
        }
    }

    public bool AddModel(string id)
    {
        if (!CanAddModel || !GenericCliProvider.ValidModel(id) || SelectedProvider?.ModelKey is not { } key) return false;
        if (ModelOptions.FirstOrDefault(o => o.Key == id) is { } match) SelectedModel = match;
        else
        {
            var s = _settings.Current;
            s.AgentModels[key] = [id, .. s.AgentModels.GetValueOrDefault(key) ?? []];
            s.SelectedAgentModels[key] = id;
            _settings.Save(s);
            RestoreChoices();
        }
        return true;
    }

    /// <summary>Effort levels with the current AI (empty = not shown).</summary>
    public IReadOnlyList<ChoiceOption> EffortOptions => IsClaudeCode ? ClaudeEfforts : SelectedProvider?.Name == "Codex" ? CodexEfforts : [];

    public bool HasModelChoice => ModelOptions.Count > 0;
    public bool HasEffortChoice => EffortOptions.Count > 0;

    [ObservableProperty] public partial ChoiceOption? SelectedModel { get; set; }
    [ObservableProperty] public partial ChoiceOption? SelectedEffort { get; set; }

    private bool _restoringChoices;

    /// <summary>On switching AI: its options, with what you chose last time.</summary>
    private void RestoreChoices()
    {
        _restoringChoices = true;
        var s = _settings.Current;
        string? saved = null;
        ModelOptions = [];
        if (SelectedProvider is { ModelKey: { } key } p)
        {
            saved = s.SelectedAgentModels.GetValueOrDefault(key);
            var ids = p.Models.Concat(s.AgentModels.GetValueOrDefault(key) ?? []).Concat(_discoveredModels);
            if (saved != null && p.AllowCustomModel) ids = ids.Prepend(saved);
            ModelOptions = [new(null, p.DefaultModel ?? Loc.T("Default"), Loc.T("Agent's default model")),
                .. ids.Where(id => !string.IsNullOrWhiteSpace(id) && id != p.DefaultModel).Distinct()
                    .Select(id => new ChoiceOption(id, id, p.Name))];
        }
        else if (IsClaudeCode) { ModelOptions = ClaudeModels; saved = s.ClaudeModel; }
        else if (SelectedProvider?.Name == "Codex") { ModelOptions = ReadCodexModels(); saved = s.CodexModel; }
        OnPropertyChanged(nameof(CanAddModel));
        OnPropertyChanged(nameof(ModelOptions));
        OnPropertyChanged(nameof(EffortOptions));
        OnPropertyChanged(nameof(HasModelChoice));
        OnPropertyChanged(nameof(HasEffortChoice));
        OnPropertyChanged(nameof(ModelButtonText));
        OnPropertyChanged(nameof(ModelButtonTip));
        SelectedModel = ModelOptions.FirstOrDefault(o => o.Key == saved) ?? ModelOptions.FirstOrDefault();
        SelectedEffort = EffortOptions.FirstOrDefault(o => o.Key == _settings.Current.Effort) ?? EffortOptions.FirstOrDefault();
        _restoringChoices = false;
    }

    partial void OnSelectedModelChanged(ChoiceOption? value)
    {
        if (_restoringChoices || value is null || !HasModelChoice) return;
        var s = _settings.Current;
        if (SelectedProvider?.ModelKey is { } key)
        {
            if (value.Key is null) s.SelectedAgentModels.Remove(key);
            else s.SelectedAgentModels[key] = value.Key;
        }
        else if (IsClaudeCode) s.ClaudeModel = value.Key;
        else s.CodexModel = value.Key;
        _settings.Save(s);
    }

    // ── What the button next to Send shows: «Opus ▮▮▯▯▯» (model name + effort bars) ──

    /// <summary>Name shown on the button: the model; if the AI doesn't allow choosing it, the permission mode.</summary>
    public string ModelButtonText => HasModelChoice ? SelectedModel?.Label ?? Loc.T("Model") : Mode?.Label ?? "";

    public string ModelButtonTip =>
        Loc.F("Permissions: {0}", Mode?.Label) +
        (HasModelChoice ? "  ·  " + Loc.F("Model: {0}", SelectedModel?.Label) : "") +
        (HasEffortChoice ? "  ·  " + Loc.F("Effort: {0}", SelectedEffort?.Label) : "");

    /// <summary>Effort bars, from less to more (Auto = all off).</summary>
    public IReadOnlyList<EffortBar> EffortBars
    {
        get
        {
            int level = SelectedEffort?.Key switch { "low" => 1, "medium" => 2, "high" => 3, "xhigh" => 4, "max" => 5, _ => 0 };
            return [.. Enumerable.Range(1, 5).Select(i => new EffortBar(3 + i * 2, i <= level))];
        }
    }

    partial void OnSelectedModelChanged(ChoiceOption? oldValue, ChoiceOption? newValue)
    {
        OnPropertyChanged(nameof(ModelButtonText));
        OnPropertyChanged(nameof(ModelButtonTip));
    }

    partial void OnSelectedEffortChanged(ChoiceOption? oldValue, ChoiceOption? newValue)
    {
        OnPropertyChanged(nameof(EffortBars));
        OnPropertyChanged(nameof(ModelButtonTip));
    }

    partial void OnSelectedEffortChanged(ChoiceOption? value)
    {
        if (_restoringChoices || value is null) return;
        var s = _settings.Current;
        s.Effort = value.Key;
        _settings.Save(s);
    }

    /// <summary>
    /// Asks Claude Code with «/usage» (local, spends no messages) and updates the line. Only with Claude Code chosen:
    /// the subscription is its own. With another AI, the line hides.
    /// </summary>
    public async Task RefreshUsageAsync(bool force = false)
    {
        if (IsCodex) { await RefreshCodexUsageAsync(); return; }
        if (!IsClaudeCode) { UsageText = null; return; }

        IReadOnlyList<UsageLimit>? limits;
        if (!force && _lastUsage is { } last && DateTime.Now - last.At < TimeSpan.FromMinutes(1)) limits = last.Limits;
        else
        {
            _usageFetch ??= ClaudeUsage.FetchAsync();
            try { limits = await _usageFetch; }
            finally { _usageFetch = null; }
            if (limits is not null) _lastUsage = (DateTime.Now, limits);
        }
        if (!IsClaudeCode) { UsageText = null; return; }
        if (limits is null || limits.Count == 0) return; // if it couldn't be read, the last seen value stays
        UsageSource = "Claude";
        ShowLimits(limits, Loc.T("Claude subscription (what you've used so far)\n"), Loc.F("\n\nUpdated at {0:HH:mm}. Click to update.", DateTime.Now));
    }

    /// <summary>
    /// Codex: what its last answer left in its history (it can't be asked without spending). If it has never
    /// answered on this PC, the line doesn't show.
    /// </summary>
    private async Task RefreshCodexUsageAsync()
    {
        var read = await CodexUsage.FetchAsync();
        if (!IsCodex) return;
        if (read is not { } r) { UsageText = null; return; }
        UsageSource = "Codex";
        ShowLimits(r.Limits, Loc.T("ChatGPT subscription used by Codex (what you've used)\n"),
            Loc.F("\n\nAs of Codex's last reply ({0}). Updates after each reply.", r.At.Date == DateTime.Today ? r.At.ToString("HH:mm") : r.At.ToString(Loc.T("MMM d, HH:mm"), Loc.Culture)));
    }

    /// <summary>Whose usage line it is: «Claude» or «Codex».</summary>
    [ObservableProperty] public partial string UsageSource { get; set; } = "Claude";

    private void ShowLimits(IReadOnlyList<UsageLimit> limits, string header, string footer)
    {
        var top = limits.MaxBy(l => l.Percent)!;
        var parts = string.Join(" · ", limits.Select(l => $"{l.Label} {l.Percent} %"));
        UsageText = top.Resets is null ? parts : Loc.F("{0} · renews {1}", parts, top.Resets);
        UsagePercent = Math.Clamp(top.Percent, 0, 100);
        UsageLevel = top.Percent >= 90 ? "high" : top.Percent >= 70 ? "warn" : "ok";
        UsageDetail = header +
                      string.Join("\n", limits.Select(l => Loc.F("• {0}: {1}% used", l.Label, l.Percent) + (l.Resets is null ? "" : Loc.F(", renews {0}", l.Resets)))) +
                      footer;
    }

    [RelayCommand]
    private Task RefreshUsage() => RefreshUsageAsync(force: true);

    private bool _reloadingProviders;

    partial void OnSelectedProviderChanged(ProviderOption? oldValue, ProviderOption? newValue)
    {
        if (!_reloadingProviders && newValue != null) SwitchAgent(newValue);
    }

    private void SwitchAgent(ProviderOption next)
    {
        if (_active.Provider == next.Name) return;
        if (_provider != null) _active.ProviderState = _provider.SaveState();
        DropProvider();
        lock (_permGate) _active.SwitchAgent(next.Name);
        RefreshAccess();
        if (_active.HasUserMessages)
        {
            if (Chat.LastOrDefault() is ChatDivider { IsSwitch: true }) Chat.RemoveAt(Chat.Count - 1);
            Chat.Add(new ChatDivider(Loc.F("Continuing with {0}", next.Name),
                _active.HandoffAfter != null ? Loc.T("Sending will share recent chat messages.") : null) { IsSwitch = true });
        }
        SaveSessionIfReady();
    }

    // ── What's sent with the message: «With Orders.cs» or «With Orders.cs · lines 3–7» (the checkbox below) ──

    /// <summary>There's an open file (not a diff) that can be sent with the message.</summary>
    public bool HasContextFile => ActiveDocument is { IsDiff: false };

    /// <summary>What the checkbox says: which file (and which lines) the AI will see.</summary>
    [ObservableProperty] public partial string ContextLabel { get; set; } = "";

    /// <summary>Chat box placeholder: if code is selected and will be sent, it invites asking about it.</summary>
    [ObservableProperty] public partial string InputPlaceholder { get; set; } = DefaultPlaceholder;

    private static readonly string DefaultPlaceholder = Loc.T("Ask the AI something…  Enter sends · / commands");
    private (int From, int To)? _selection;

    /// <summary>The window notifies when the editor's selection changes (null = nothing selected).</summary>
    public void RefreshContextLabel((int From, int To)? selection = null)
    {
        _selection = selection;
        if (ActiveDocument is not { IsDiff: false } doc)
        {
            ContextLabel = "";
            InputPlaceholder = DefaultPlaceholder;
            return;
        }
        ContextLabel = Loc.F("With {0}", doc.Title); // the selected lines are already stated by the chat box
        InputPlaceholder = IncludeContext && selection is { } sel
            ? (sel.From == sel.To ? Loc.F("Ask about line {0} of {1}…", sel.From, doc.Title) : Loc.F("Ask about lines {0}–{1} of {2}…", sel.From, sel.To, doc.Title))
            : DefaultPlaceholder;
    }

    partial void OnIncludeContextChanged(bool value) => RefreshContextLabel(_selection);

    partial void OnActiveDocumentChanged(EditorDocument? value)
    {
        TouchRecent(value);
        OnPropertyChanged(nameof(HasContextFile));
        RefreshContextLabel();
        // If the AI (or another program) changed the file and you have no unsaved changes, it reloads.
        if (value is { IsDiff: false, IsDirty: false, ChangedOnDisk: true }) { value.Reload(); _ = AssignBaselineAsync(value); }
        SaveSessionIfReady(); // remember the open tabs and the active one
    }

    // ───────────────────────── Chat ─────────────────────────

    // ───────────────────────── Processes left in the background ─────────────────────────

    /// <summary>Something is running from this project: what the AI left or a server started from its folder.</summary>
    [ObservableProperty] public partial bool HasBackgroundWork { get; set; }

    /// <summary>What's running, one per row (the server, the watcher…), to see and stop each one separately.</summary>
    public ObservableCollection<BackgroundRow> BackgroundItems { get; } = [];

    /// <summary>How many there are (the number shows on the icon when there are two or more).</summary>
    [ObservableProperty] public partial int BackgroundCount { get; set; }

    // A server may start or crash without BooSight knowing (from a terminal, from an earlier session…): checked every so often.
    private readonly DispatcherTimer _backgroundPoll = new() { Interval = TimeSpan.FromSeconds(8) };

    private void OnBackgroundChanged() => Application.Current?.Dispatcher.InvokeAsync(() => _ = RefreshBackgroundAsync());

    private int _backgroundRefresh;

    /// <summary>Checks again what's running (the window also calls it when opening the list).</summary>
    public async Task RefreshBackgroundAsync()
    {
        int ticket = ++_backgroundRefresh;
        IReadOnlyList<BackgroundItem> items;
        var extras = ExtraFolders.ToList();
        try { items = await Task.Run(() => BackgroundProcesses.Snapshot(Root, extras)); }
        catch (Exception ex) { BooLog.Error("segundo plano", ex); return; }
        if (ticket != _backgroundRefresh) return; // a newer one arrived meanwhile

        // With no changes, the list isn't touched (otherwise the open list would flicker every few seconds).
        var pids = items.Select(i => (i.Pid, string.Join(',', i.Ports))).ToList();
        if (!pids.SequenceEqual(BackgroundItems.Select(r => (r.Pid, string.Join(',', r.Urls.Select(u => u[(u.IndexOf(':') + 1)..]))))))
        {
            BackgroundItems.Clear();
            foreach (var item in items)
            {
                var row = new BackgroundRow(item);
                if (item.ProjectRoot is { } pr && ProjectOf(pr + Path.DirectorySeparatorChar + "x") is { } p)
                {
                    row.Project = p.Name;
                    row.ProjectBrush = Themes.ThemeManager.TintBrush(p.Tint);
                }
                BackgroundItems.Add(row);
            }
        }
        BackgroundCount = BackgroundItems.Count;
        HasBackgroundWork = BackgroundCount > 0;

        // Did the AI just start a server? (the first time only what was already there is noted)
        // Counts what hangs from the AI and, while it works or right after, any new server of the project
        // (the AI sometimes launches it «detached», with Start-Process or similar).
        bool aiWindow = IsBusy || DateTime.Now - _lastTurnEnd < TimeSpan.FromSeconds(90);
        var allUrls = BackgroundItems.SelectMany(r => r.Urls).ToHashSet();
        var agentUrls = BackgroundItems.Where(r => r.ByAgent).SelectMany(r => r.Urls).ToHashSet();
        var fresh = !_bgPrimed ? []
            : (aiWindow ? allUrls : agentUrls).Except(_knownAgentUrls).ToList();
        _knownAgentUrls = allUrls;
        _bgPrimed = true;
        if (fresh.Count > 0) ServersStarted?.Invoke(fresh);
    }

    private HashSet<string> _knownAgentUrls = [];
    private DateTime _lastTurnEnd = DateTime.MinValue;
    private bool _bgPrimed;

    /// <summary>The AI started something listening on a port (to open it in BooSight's browser).</summary>
    public event Action<IReadOnlyList<string>>? ServersStarted;

    [RelayCommand]
    private async Task StopBackgroundItem(BackgroundRow? row)
    {
        if (row is null) return;
        BackgroundItems.Remove(row); // it leaves the list immediately; the real check comes later
        BackgroundCount = BackgroundItems.Count;
        HasBackgroundWork = BackgroundCount > 0;
        await Task.Run(() => BackgroundProcesses.StopOne(row.Pid, Root, row.Started));
        Chat.Add(Transient(row.HasUrls ? Loc.F("Stopped {0} ({1}).", row.Name, string.Join(", ", row.Urls)) : Loc.F("Stopped {0}.", row.Name)));
        await RefreshBackgroundAsync();
    }

    [RelayCommand]
    private async Task StopBackground()
    {
        var rows = BackgroundItems.ToList();
        BackgroundItems.Clear();
        BackgroundCount = 0;
        HasBackgroundWork = false;
        await Task.Run(() =>
        {
            foreach (var r in rows) BackgroundProcesses.StopOne(r.Pid, Root, r.Started);
            BackgroundProcesses.Stop(Root);
        });
        Chat.Add(Transient(Loc.T("Stopped everything that was running in this project.")));
        await RefreshBackgroundAsync();
    }

    /// <summary>Opens in the browser the address of a server the AI left.</summary>
    [RelayCommand]
    private void OpenUrl(string? hostPort)
    {
        if (string.IsNullOrEmpty(hostPort)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("http://" + hostPort) { UseShellExecute = true }); }
        catch (Exception) { /* sin navegador */ }
    }

    /// <summary>When the window closes: stop listening to global events.</summary>
    public void Detach()
    {
        BackgroundProcesses.Changed -= OnBackgroundChanged;
        _backgroundPoll.Stop();
        _usageTimer.Stop();
    }

    // ───────────────────────── Permissions (commands Claude asks for) ─────────────────────────

    // What's said «always» is saved in the conversation (survives closing BooSight). Checked from the MCP server's thread.
    private readonly object _permGate = new();

    /// <summary>Bash and PowerShell commands are the same thing to the user: «always» applies to both.</summary>
    private static string PermissionGroup(string toolName) => toolName is "Bash" or "PowerShell" ? "Bash" : toolName;

    bool IPermissionHost.IsAlwaysAllowed(string toolName)
    {
        lock (_permGate) return _active.AlwaysAllowed.Contains(PermissionGroup(toolName));
    }

    void IPermissionHost.Present(PermissionRequest request) =>
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            Chat.Add(request.IsQuestion ? new QuestionCard(request) : new PermissionCard(request));
            // The AI is stopped waiting for you: make it noticeable even if BooSight is behind (except in focus mode).
            if (!Attention.ShouldInterruptPermission()) return;
            var window = Application.Current.Windows.OfType<WorkspaceWindow>().FirstOrDefault(w => w.DataContext == this);
            window?.FlashIfInactive();
            if (window is { IsActive: false })
                SystemNotifier.ShowNotice(request.IsQuestion ? Loc.F("The AI is asking you something · {0}", ProjectName) : Loc.F("The AI is waiting for your permission · {0}", ProjectName),
                    request.Title, () => { window.Show(); window.Activate(); });
        });

    [RelayCommand]
    private void AllowPermission(PermissionCard? card) => card?.Resolve(PermissionDecision.Allow, Loc.T("Allowed"));

    [RelayCommand]
    private void AllowPermissionAlways(PermissionCard? card)
    {
        if (card is null) return;
        var group = PermissionGroup(card.Request.ToolName);
        lock (_permGate) if (!_active.AlwaysAllowed.Contains(group)) _active.AlwaysAllowed.Add(group);
        var text = card.IsCommand ? Loc.T("Allowed · the next commands in this conversation won't ask") : Loc.T("Always allowed in this conversation");
        card.Resolve(PermissionDecision.AllowAlways, text);
        RefreshAccess();
        // If Claude had asked for several at once, those of the same type are answered too.
        foreach (var other in Chat.OfType<PermissionCard>().Where(c => c.IsPending && PermissionGroup(c.Request.ToolName) == group).ToList())
            other.Resolve(PermissionDecision.Allow, text);
        SaveSession();
    }

    [RelayCommand]
    private void DenyPermission(PermissionCard? card) => card?.Resolve(PermissionDecision.Deny, Loc.T("Not allowed"));

    private void DenyPendingPermissions(string reason)
    {
        foreach (var card in Chat.OfType<PermissionCard>().Where(c => c.IsPending).ToList())
            card.Resolve(PermissionDecision.Deny, reason);
        foreach (var card in Chat.OfType<QuestionCard>().Where(c => c.IsPending).ToList())
            card.Resolve(PermissionDecision.Deny, reason);
    }

    // ───────────────────────── Attached images ─────────────────────────

    /// <summary>Images ready for the next message (already copied to the attachments folder).</summary>
    public ObservableCollection<string> PendingImages { get; } = [];

    /// <summary>Adds images (pasted, dragged or chosen). Returns how many were added.</summary>
    public int AddImages(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (var path in paths.Where(Attachments.IsImage))
        {
            try
            {
                PendingImages.Add(Attachments.Import(path));
                added++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Chat.Add(Transient(Loc.F("Couldn't attach {0}: {1}.", Path.GetFileName(path), Doctor.Why(ex))));
            }
        }
        return added;
    }

    public void AddClipboardImage(System.Windows.Media.Imaging.BitmapSource image)
    {
        try { PendingImages.Add(Attachments.SaveClipboardImage(image)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Chat.Add(Transient(Loc.F("Couldn't paste the image: {0}.", Doctor.Why(ex))));
        }
    }

    [RelayCommand]
    private void AttachImages()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("Attach images"),
            Filter = Loc.T("Images|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp"),
            Multiselect = true,
        };
        if (dialog.ShowDialog() == true) AddImages(dialog.FileNames);
    }

    [RelayCommand]
    private void RemovePendingImage(string? path)
    {
        if (path is not null) PendingImages.Remove(path);
    }

    /// <summary>Opens a chat image with the Windows viewer.</summary>
    [RelayCommand]
    private void OpenImage(string? path)
    {
        if (path is null || !File.Exists(path)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception) { /* sin visor asociado */ }
    }

    // ───────────────────────── Message queue ─────────────────────────

    /// <summary>Messages written while the AI was working; sent one after another, in order, when each turn ends.</summary>
    public ObservableCollection<QueuedMessage> Queue { get; } = [];

    /// <summary>Takes a message out of the queue and puts it back in the text box to change it.</summary>
    [RelayCommand]
    private void EditQueued(QueuedMessage? item)
    {
        if (item is null || !Queue.Remove(item)) return;
        RestoreToInput([item]);
    }

    [RelayCommand]
    private void RemoveQueued(QueuedMessage? item)
    {
        if (item is not null) Queue.Remove(item);
    }

    /// <summary>Puts queued messages back in the text box (before whatever was already typed) with their images.</summary>
    private void RestoreToInput(IReadOnlyList<QueuedMessage> items)
    {
        var texts = items.Select(i => i.Text).Append(Input.Trim()).Where(t => t.Length > 0);
        Input = string.Join("\n\n", texts);
        var images = items.SelectMany(i => i.Images).ToList();
        for (int i = 0; i < images.Count; i++) PendingImages.Insert(i, images[i]);
    }

    // While the AI works you can also «send»: the message goes to the queue.
    private bool CanSend() => SelectedProvider is not null && (!string.IsNullOrWhiteSpace(Input) || PendingImages.Count > 0);

    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    private async Task Send()
    {
        var text = Input.Trim();
        Input = "";
        var images = PendingImages.ToList();
        PendingImages.Clear();
        if (text.Length == 0 && images.Count > 0) text = images.Count == 1 ? Loc.T("Look at this image.") : Loc.T("Look at these images.");

        if (IsBusy)
        {
            // While it works: if the AI supports it (Claude Code), it's told right away and takes it into account in this work;
            // if not (or it has images), to the queue for when it finishes.
            // «/» commands aren't told mid-work: BooSight's (/nuevo…) would go as text.
            if (images.Count == 0 && !text.StartsWith('/') && TrySendLive(text)) return;
            Queue.Add(new QueuedMessage(text, images, BuildPrompt(text)));
            return;
        }

        await Process(text, images, BuildPrompt(text));

        // What was written meanwhile, in order. (Stop puts the queue back in the text box, so there's nothing here by now.)
        while (Queue.Count > 0 && !IsBusy)
        {
            var next = Queue[0];
            Queue.RemoveAt(0);
            await Process(next.Text, next.Images, next.Prompt, next.ModeOverride);
        }
    }

    // ── Messages while it works ──

    /// <summary>Can it be told something now and take it into account in what it's doing?</summary>
    public bool CanSendLive => IsBusy && _provider is { SupportsLiveMessages: true };

    /// <summary>Working with an AI that doesn't accept mid-work messages: it can only be queued.</summary>
    public bool QueueOnly => IsBusy && !CanSendLive;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSendLive));
        OnPropertyChanged(nameof(QueueOnly));
    }

    // The «sent while working» notices, in order: as each one is confirmed, it becomes «has read it».
    private readonly Queue<ChatMessage> _liveNotes = new();

    private bool TrySendLive(string text)
    {
        if (_provider is not { SupportsLiveMessages: true } p || !p.SendLive(BuildPrompt(text))) return false;
        Chat.Add(new ChatMessage(ChatRole.User, text) { Turn = _active.Turn });
        var note = new ChatMessage(ChatRole.Info, Loc.T("↳ Sent while it works: it'll take it into account as soon as it can."));
        Chat.Add(note);
        _liveNotes.Enqueue(note);
        Agents.UserSaidLive(text);
        return true;
    }

    /// <summary>«For later»: to the queue even if it could be told right away.</summary>
    [RelayCommand]
    private void QueueForLater()
    {
        var text = Input.Trim();
        var images = PendingImages.ToList();
        if (text.Length == 0 && images.Count == 0) return;
        Input = "";
        PendingImages.Clear();
        if (text.Length == 0) text = images.Count == 1 ? Loc.T("Look at this image.") : Loc.T("Look at these images.");
        Queue.Add(new QueuedMessage(text, images, BuildPrompt(text)));
    }

    /// <summary>
    /// An «AI» tool (explain the project, review the code…): sent right away, in a new conversation
    /// (the current one stays in the history). Look-only ones go as «Read only» for that message, without touching your mode.
    /// If the AI is working, it waits in the queue.
    /// </summary>
    public async Task RunToolAsync(string title, string prompt, bool readOnly)
    {
        if (SelectedProvider is null)
        {
            Chat.Add(Transient(Loc.T("Pick an AI above to use this tool.")));
            return;
        }
        var mode = readOnly ? PermissionMode.ReadOnly : Mode.Mode;
        if (!readOnly && mode == PermissionMode.ReadOnly)
        {
            if (!Views.BooDialog.Confirm(null, Loc.T("Allow this tool to edit files?"),
                Loc.F("You selected read-only mode. “{0}” needs permission to edit files for this task.", title),
                Loc.T("Allow this task"))) return;
            mode = PermissionMode.Edit;
        }
        if (IsBusy)
        {
            Queue.Add(new QueuedMessage(prompt, [], prompt) { ModeOverride = mode });
            Chat.Add(Transient(Loc.F("“{0}” is in the queue: it starts when the AI finishes.", title)));
            return;
        }
        NewConversation();
        await Process(prompt, [], prompt, mode);
        while (Queue.Count > 0 && !IsBusy)
        {
            var next = Queue[0];
            Queue.RemoveAt(0);
            await Process(next.Text, next.Images, next.Prompt, next.ModeOverride);
        }
    }

    /// <summary>
    /// Stops using the current AI (another conversation, another AI, the window closes). Claude Code stays open between
    /// messages: here it's closed, with everything it had in the background.
    /// </summary>
    private void DropProvider()
    {
        ForgetPromptExtras();
        if (_provider is Ai.ClaudeCodeProvider claude)
        {
            claude.UnpromptedOutput -= OnUnpromptedOutput;
            claude.IdleEvent -= OnIdleEvent;
        }
        _provider?.Close();
        _provider = null;
        Agents.StopBackground();
    }

    /// <summary>What a background subagent does between messages: to the «Agents» tab.</summary>
    private void OnIdleEvent(AgentEvent e) => Application.Current?.Dispatcher.BeginInvoke(() => Agents.Handle(e));

    /// <summary>Cuts the subagents still in the background (the conversation continues with the next message).</summary>
    [RelayCommand]
    private void StopBackgroundAgents()
    {
        if (IsBusy) return;
        _provider?.Close();
        Agents.StopBackground();
    }

    /// <summary>When the project window closes.</summary>
    public void CloseProvider() => DropProvider();

    /// <summary>
    /// Claude started writing without a message from you: something it left in the background finished (a subagent, a command).
    /// A turn is opened to show it, as if it had answered.
    /// </summary>
    private void OnUnpromptedOutput() => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        if (!IsBusy && _provider is not null) _ = UnpromptedAsync();
    });

    private async Task UnpromptedAsync()
    {
        await Process("", [], "", unprompted: true);
        await DrainQueueAsync(); // what you wrote meanwhile is sent afterwards, as after a normal turn
    }

    /// <summary>Sends what was waiting in the queue, in order.</summary>
    private async Task DrainQueueAsync()
    {
        while (Queue.Count > 0 && !IsBusy)
        {
            var next = Queue[0];
            Queue.RemoveAt(0);
            await Process(next.Text, next.Images, next.Prompt, next.ModeOverride);
        }
    }

    private async Task Process(string text, List<string> images, string prompt, PermissionMode? modeOverride = null, bool unprompted = false)
    {
        UsageToday.AiWorked();
        // «/» commands: BooSight's are handled here; the rest only Claude Code understands.
        if (text.StartsWith('/'))
        {
            var name = text[1..].Split(' ', 2)[0].ToLowerInvariant();
            switch (name)
            {
                case "nuevo" or "clear" or "new":
                    NewConversation();
                    return;
                case "historial" or "history":
                    IsHistoryOpen = true;
                    return;
            }
            if (!IsClaudeCode)
            {
                Chat.Add(Transient(Loc.F("Slash commands are Claude Code's; {0} doesn't understand them. Ask in plain words.", SelectedProvider?.Name)));
                return;
            }
        }

        _active.Turn++;
        _turnFailed = false;
        if (unprompted) Chat.Add(new ChatMessage(ChatRole.Info, Loc.T("↻ Something the AI had running in the background finished:")));
        else
        {
            Chat.Add(new ChatMessage(ChatRole.User, text) { Images = images, Turn = _active.Turn });
            _lastTurn = (text, images, prompt, modeOverride); // in case it fails: «Retry» sends it again as is
        }
        Agents.StartTurn(SelectedProvider?.Name ?? Loc.T("AI"), unprompted ? Loc.T("(what it had in the background)") : text); // the «Agents» tab and the turn's tokens
        bool cancelled = false;
        _turnDone = false;
        var turnClock = System.Diagnostics.Stopwatch.StartNew();
        int filesChanged = 0;
        ChangeSet? turnSet = null;
        StartTurnLog();

        if (_provider is null)
        {
            _provider = SelectedProvider!.Create();
            if (_provider is Ai.ClaudeCodeProvider claude)
            {
                claude.UnpromptedOutput += OnUnpromptedOutput;
                claude.IdleEvent += OnIdleEvent;
            }
            if (_active.Provider == SelectedProvider.Name && _active.ProviderState is { } state)
                _provider.LoadState(state);
        }
        var extras = ExtraFolders.ToList();
        bool transfer = !unprompted && !prompt.StartsWith('/') && _active.HandoffAfter != null;
        var current = unprompted ? "" : WithFolders(WithBrowser(WithTasks(prompt, text)));
        var request = new TurnRequest(Root, ProjectName, transfer ? _active.WithPreviousAgentContext(current) : current, modeOverride ?? Mode.Mode, images,
            Model: HasModelChoice ? SelectedModel?.Key : null, Effort: HasEffortChoice ? SelectedEffort?.Key : null, ExtraDirs: extras);

        _turnStartedAt = DateTime.Now; // now: «Stop» during the project snapshot mustn't stop the previous turn's work
        IsBusy = true;
        _cts = new CancellationTokenSource();
        PermissionBroker.Register(this); // if Claude asks permission for a command, it's asked in this chat
        // "It's working…" is shown by the window (the ghost thinks above the text box while IsBusy).

        Checkpoint? checkpoint = null;
        var turnStart = DateTimeOffset.Now;
        try
        {
            turnStart = DateTimeOffset.Now;
            checkpoint = await Task.Run(() => Checkpoint.Take(Root, extras));
            StartSteps(checkpoint, extras); // a checkpoint for each file the AI writes
            var progress = new Progress<AgentEvent>(OnEvent);
            await Task.Run(() => _provider.RunTurnAsync(request, progress, _cts.Token));
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            Chat.Add(new ChatMessage(ChatRole.Info, Loc.T("Stopped.")));
        }
        catch (Exception ex)
        {
            BooLog.Error("AI turn", ex);
            AddAgentError(ex.Message);
        }
        finally
        {
          // Whatever happens while reviewing the changes, the turn closes: otherwise BooSight would stay «working».
          try
          {
            // Paint the events still queued before the changes card.
            await Dispatcher.Yield(DispatcherPriority.Background);

            var steps = FinishSteps();
            if (checkpoint is not null)
            {
                var changes = await Task.Run(checkpoint.Compare);
                if (changes.Count > 0)
                {
                    // How they were before and how they ended up is saved: that way the diff can be seen another day.
                    filesChanged = changes.Count;
                    FilesSaved?.Invoke([.. changes.Select(c => c.FullPath)]);
                    var id = await Task.Run(() => ChangeStore.Save(changes));
                    var set = turnSet = LabelChanges(new ChangeSet(changes) { Id = id });
                    GroupByDecision(set, turnStart);
                    AttachSteps(set, steps);
                    Chat.Add(set);
                    foreach (var d in Documents.Where(d => !d.IsDiff && changes.Any(c => string.Equals(c.FullPath, d.FullPath, StringComparison.OrdinalIgnoreCase))))
                        _ = AssignBaselineAsync(d);
                    AfterFilesChanged(changes.Any(c => c.Kind != ChangeKind.Modified));
                }
            }
          }
          catch (Exception ex)
          {
              BooLog.Error("review the turn's changes", ex);
              ChatFailed(Loc.T("Couldn't go over this turn's changes"), ex);
          }

            if (transfer && _turnDone && !cancelled && !_turnFailed) _active.HandoffAfter = null;
            Agents.EndTurn(cancelled);
            // Turn summary: which AI and model, how long it took, what it did and what it spent.
            if (_turnDone || cancelled)
                Chat.Add(new TurnSummary(SelectedProvider?.Name ?? Loc.T("AI"), HasModelChoice && SelectedModel?.Key is not null ? SelectedModel.Label : null,
                    (int)turnClock.Elapsed.TotalSeconds, Agents.ContextSize, Agents.TokensNew, Agents.TokensWritten,
                    Agents.Agents.Sum(a => a.ActionCount), Agents.Agents.Count, filesChanged, cancelled, Agents.ContextWindow));
            EndTurnLog(text, turnClock.Elapsed, filesChanged, cancelled, turnSet); // for «while you were away» and the long task notice
            PermissionBroker.Unregister(this);
            DenyPendingPermissions(Loc.T("The AI finished before you answered."));
            IsBusy = false;
            _lastTurnEnd = DateTime.Now;
            _ = RefreshBackgroundAsync(); // whatever it left running, now (not at the next check)
            if (IsClaudeCode || IsCodex) _ = RefreshUsageAsync(force: true); // what this turn just spent
            _cts.Dispose();
            _cts = null;
            SaveSession(); // after each answer: if BooSight closes, the conversation is still there
        }
    }

    /// <summary>
    /// What the AI does (read, search, edit…) goes together in a single collapsible group («Read 3 files · 7 searches»)
    /// instead of one line per action amid the answer text.
    /// </summary>
    private void AddActivity(string text)
    {
        _lastActivity = text; // to name the next step (the checkpoints)
        if (Chat.LastOrDefault() is ActivityGroup { SavedInfo: null } group) group.Add(text);
        else Chat.Add(new ActivityGroup(text));
    }

    /// <summary>What happens inside each turn (agents, subagents, tokens): the «Agents» tab and the «thinking…» strip.</summary>
    public AgentMonitor Agents { get; } = new();

    private void OnEvent(AgentEvent e)
    {
        Agents.Handle(e);
        TrackTests(e);
        switch (e)
        {
            case CompactedEvent c:
                ForgetPromptExtras(); // after summarising it may have lost the tasks or the page: tell it again
                Chat.Add(new ChatMessage(ChatRole.Info,
                    (c.Auto ? Loc.T("🗜 The conversation was filling up and the AI summarized what came before to make room") : Loc.T("🗜 Conversation summarized (/compact)")) +
                    (c.Before > 0 ? Loc.F(": from {0}", ClaudeCodeProvider.Tokens(c.Before)) + (c.After > 0 ? Loc.F(" to {0}", ClaudeCodeProvider.Tokens(c.After)) : "") : "") +
                    Loc.T(". It may have forgotten details of what came before: if something matters, remind it.")));
                break;
            case LiveMessageReadEvent:
                if (_liveNotes.TryDequeue(out var note)) note.Text = Loc.T("✓ It's read it: it takes it into account from now on.");
                break;
            case TextEvent t:
                // The [[tarea-hecha:…]] markers aren't shown: they tick off the task and a notice shows in the chat.
                var said = TakeTaskMarks(t.Text, out var closed);
                if (said.Length > 0) Chat.Add(new ChatMessage(ChatRole.Assistant, said) { Turn = _active.Turn, Agent = SelectedProvider?.Name });
                foreach (var task in closed)
                    Chat.Add(new ChatMessage(ChatRole.Info, Loc.F("✓ Task ticked off: “{0}”", task.Text) + (task.ClosedNote is { } n ? $" — {n}" : "")));
                break;
            case ActivityEvent a: AddActivity(a.Text); break;
            case ErrorEvent err: AddAgentError(err.Text); break;
            case DoneEvent: _turnDone = true; break;
        }
        // Commands (and their output) also go to the window's read-only terminal tab.
        if (e is CommandStartedEvent or CommandOutputEvent) AgentCommand?.Invoke(e, SelectedProvider?.Name ?? Loc.T("AI"));
    }

    /// <summary>The AI ran a command or its output arrived (on the UI thread). The second value is the AI's name.</summary>
    public event Action<AgentEvent, string>? AgentCommand;

    /// <summary>Is the chosen AI Claude Code? («/» commands and their menu are its own).</summary>
    public bool IsClaudeCode => SelectedProvider?.Name == "Claude Code";
    public bool IsCodex => SelectedProvider?.Name == Loc.T("Codex");

    // ───────────────────────── When the AI fails: one sentence, the fix and the technical part folded ─────────────────────────

    private (string Text, List<string> Images, string Prompt, PermissionMode? Mode)? _lastTurn;

    /// <summary>An AI error in human language, with its fix if recognised. The technical output goes folded below.</summary>
    private void AddAgentError(string raw)
    {
        _turnFailed = true;
        var provider = SelectedProvider?.Name ?? Loc.T("The AI");
        Task Retry() { _ = RetryLastAsync(); return Task.CompletedTask; }
        var fix = Doctor.FromAgentError(raw, provider, Retry, () => ConfigureApisCommand.Execute(null), UseOtherProviderAsync)
                  ?? new Trouble("ai", Loc.F("{0} failed to answer.", provider), Loc.T("Retry"), async _ => { await Retry(); return null; }) { Detail = raw };
        Chat.Add(new ChatMessage(ChatRole.Error, fix.Message) { Fix = fix });
    }

    /// <summary>A failure in the chat: the sentence («Couldn't open X: it's locked.») and the technical part folded below.</summary>
    private void ChatFailed(string what, Exception ex)
    {
        BooLog.Error(what, ex);
        var t = Doctor.Failed(what, ex);
        Chat.Add(new ChatMessage(ChatRole.Error, t.Message) { Fix = t });
    }

#if DEBUG
    public void DevAgentError(string raw) => AddAgentError(raw);
#endif

    /// <summary>Sends the last message again (after fixing what failed).</summary>
    private async Task RetryLastAsync()
    {
        if (IsBusy || _lastTurn is not { } t) return;
        await Process(t.Text, t.Images, t.Prompt, t.Mode);
        // What was waiting in the queue follows, as after a normal turn.
        while (Queue.Count > 0 && !IsBusy)
        {
            var next = Queue[0];
            Queue.RemoveAt(0);
            await Process(next.Text, next.Images, next.Prompt, next.ModeOverride);
        }
    }

    /// <summary>Carries on with another of your AIs and resends. Returns its name, or null if there's no other.</summary>
    private Task<string?> UseOtherProviderAsync()
    {
        var other = Providers.FirstOrDefault(p => p != SelectedProvider && !p.Name.StartsWith("Ollama", StringComparison.Ordinal))
                    ?? Providers.FirstOrDefault(p => p != SelectedProvider);
        if (other is null) return Task.FromResult<string?>(null);
        SelectedProvider = other;
        _ = RetryLastAsync();
        return Task.FromResult<string?>(other.Name);
    }

    /// <summary>«/» commands for the text box menu, depending on the chosen AI.</summary>
    public IReadOnlyList<SlashCommand> AvailableCommands => SlashCommands.For(IsClaudeCode);

    private string BuildPrompt(string text)
    {
        // A command («/compact», «/init»…) goes as is: adding the editor context would break it.
        if (text.StartsWith('/')) return text;
        if (!IncludeContext || ActiveDocument is not { IsDiff: false } doc) return text;

        var path = doc.RelPath.Replace('\\', '/');
        if (GetSelection?.Invoke() is { } sel && sel.Text.Length > 0)
            return Loc.F("{0}\n\n[Context: in the editor I have `{1}` open and I've selected lines {2}–{3}:]\n```\n{4}\n```", text, path, sel.FromLine, sel.ToLine, sel.Text);
        return Loc.F("{0}\n\n[Context: in the editor I have `{1}` open.]", text, path);
    }

    private bool CanStop() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        DenyPendingPermissions(Loc.T("Stopped."));
        // When stopping, the queue doesn't carry on by itself: it goes back to the text box so you decide what to send.
        if (Queue.Count > 0)
        {
            var items = Queue.ToList();
            Queue.Clear();
            RestoreToInput(items);
            Chat.Add(Transient(items.Count == 1
                ? Loc.T("The queued message went back to the text box.")
                : Loc.F("The {0} queued messages went back to the text box.", items.Count)));
        }
        _cts?.Cancel(); // cuts the AI and everything hanging from it (its commands)
        _ = StopTurnProcessesAsync(); // and whatever it started loose in this turn (a server, a watch…)
    }

    [RelayCommand]
    private void NewConversation()
    {
        if (IsBusy) { Chat.Add(Transient(Loc.T("Wait until the AI finishes (or press Stop) to start another conversation."))); return; }
        SaveSession(); // the current one stays in the history
        StartNewConversation(History.Count > 0
            ? Loc.T("New conversation. The earlier ones are in the history (the clock at the top).")
            : Loc.T("New conversation."));
        SaveSession();
    }

    // ───────────────────────── AI changes ─────────────────────────

    [RelayCommand]
    private void ShowDiff(ChangeRow row)
    {
        // A single diff per file: if it was already open, it's replaced in place (no duplicate tabs).
        var diff = EditorDocument.OpenDiff(row.Change);
        var same = Documents.FirstOrDefault(d => d.IsDiff && string.Equals(d.FullPath, diff.FullPath, StringComparison.OrdinalIgnoreCase));
        if (same is not null)
        {
            diff.IsPreview = same.IsPreview;
            _mru.Remove(same);
            Documents[Documents.IndexOf(same)] = diff;
            ActiveDocument = diff;
            return;
        }
        OpenTab(diff, preview: true); // reviewing changes file by file uses a single tab
    }

    /// <summary>From the diff: opens the file in the editor.</summary>
    [RelayCommand]
    private void OpenDiffFile()
    {
        if (ActiveDocument is not { IsDiff: true } diff) return;
        if (!File.Exists(diff.FullPath))
        {
            Chat.Add(Transient(Loc.F("{0} no longer exists.", diff.RelPath)));
            return;
        }
        OpenFile(new FileNode(Path.GetFileName(diff.FullPath), diff.FullPath, false));
    }

    /// <summary>
    /// From an old «files changed» summary (without BooSight's saved changes): its changes with the copy
    /// Claude Code saved or with git; if there's nothing to compare with, the file in the editor.
    /// The text is «path/file.cs (+3 −1)».
    /// </summary>
    [RelayCommand]
    private async Task OpenChangedFile(string? item)
    {
        if (string.IsNullOrEmpty(item)) return;
        var rel = item.Split(" (", 2)[0].Trim();
        var full = Path.GetFullPath(Path.Combine(Root, rel));
        if (await ShowChangesAsync(full)) return;
        if (!File.Exists(full))
        {
            Chat.Add(Transient(Loc.F("{0} no longer exists.", rel)));
            return;
        }
        OpenFile(new FileNode(Path.GetFileName(full), full, false));
    }

    [RelayCommand]
    private void Revert(ChangeRow row)
    {
        if (row.IsReverted) return;
        if (IsBusy) { Chat.Add(Transient(Loc.T("Wait for the AI to finish before undoing: otherwise its changes would mix with yours."))); return; }
        try
        {
            row.Change.Revert();
            row.IsReverted = true;
            // The «by decision» view updates: that file's decisions are now undone (fully or partly).
            foreach (var g in Chat.OfType<ChangeSet>().SelectMany(s => s.Decisions).Where(g => g.Parts.Any(p => p.File.Row == row)))
                g.State = g.Parts.All(p => p.File.Row.IsReverted) ? DecisionState.Reverted : DecisionState.Partial;
            AfterFilesChanged(row.Change.Kind != ChangeKind.Modified);
        }
        catch (Exception ex)
        {
            ChatFailed(Loc.F("Couldn't undo {0}", row.Change.RelPath), ex);
        }
    }

    [RelayCommand]
    private void RevertAll(ChangeSet set) => RevertWithLaterTurns(set);

    // ───────────────────────── Review by decision ─────────────────────────

    /// <summary>Groups the changes card by the decisions the AI explained in this turn.</summary>
    private void GroupByDecision(ChangeSet set, DateTimeOffset since)
    {
        var names = NamedRoots.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var decisions = _store.Items.Where(e => e.CreatedAt >= since && names.Contains(e.Project))
                                    .OrderBy(e => e.CreatedAt).ToList();
        try
        {
            var groups = DecisionReview.Group(set.Changes.ToList(), decisions);
            foreach (var g in groups) set.Decisions.Add(g);
        }
        catch (Exception ex) { BooLog.Error("Group by decision", ex); }
        set.HasDecisions = set.Decisions.Count > 0;
        set.ShowFiles = !set.HasDecisions;
    }

    /// <summary>Ctrl+Alt+M from the editor: focus mode, with its notice in the chat.</summary>
    public void ToggleFocus()
    {
        bool on = !Attention.Focus;
        var summary = Attention.SetFocus(on);
        Chat.Add(Transient(on
            ? Loc.T("Focus mode: nothing interrupts you (no notifications or flashes). Permissions still show up here. Ctrl+Alt+M to turn it off.")
            : summary ?? Loc.T("Focus mode off.")));
    }

    [RelayCommand]
    private void AcceptDecision(DecisionGroup g)
    {
        if (g.IsPending) g.State = DecisionState.Accepted;
    }

    [RelayCommand]
    private void RevertDecision(DecisionGroup g)
    {
        if (g.State is DecisionState.Reverted) return;
        if (IsBusy) { Chat.Add(Transient(Loc.T("Wait for the AI to finish before undoing: otherwise its changes would mix with yours."))); return; }
        var redo = RedoCard.Begin(Loc.F("You undid “{0}”.", g.Title), g.Files.Select(r => r.Change.FullPath));
        var errors = g.Revert();
        redo.Complete();
        foreach (var err in errors) Chat.Add(new ChatMessage(ChatRole.Error, err));
        if (redo.ChangedAnything) Chat.Add(redo);
        AfterFilesChanged(g.Files.Any(r => r.Change.Kind != ChangeKind.Modified));
        foreach (var d in Documents.Where(d => !d.IsDiff && g.Files.Any(r => string.Equals(r.Change.FullPath, d.FullPath, StringComparison.OrdinalIgnoreCase))))
            _ = AssignBaselineAsync(d);
    }

    [RelayCommand]
    private void ToggleChangeView(ChangeSet set) => set.ShowFiles = !set.ShowFiles;

    /// <summary>Opens a decision's explanation in the main window.</summary>
    [RelayCommand]
    private void OpenDecision(DecisionGroup g)
    {
        if (g.Explanation is { } e && Application.Current.MainWindow?.DataContext is ViewModels.MainViewModel main) main.ShowExplanation(e.Id);
    }

    /// <summary>
    /// After switching branch, pulling, stashing…: what's open is reread (only if it changed on disk, so
    /// undo isn't lost), what no longer exists on this branch is closed and the margin marks compare with the new commit.
    /// </summary>
    public void AfterGitChanged()
    {
        foreach (var d in Documents.Where(d => d is { IsDiff: false, IsDirty: false }).ToList())
        {
            if (!File.Exists(d.FullPath)) CloseDocument(d);
            else if (d.ChangedOnDisk) d.Reload();
        }
        ReloadTree();
        RefreshBaselines();
    }

    /// <summary>Coming back to the window (from another editor, the explorer…): open files edited elsewhere are reread.
    /// Only those without unsaved changes; the others are protected when saving («The file changed outside the editor»).</summary>
    public void RefreshFromDisk() => AfterFilesChanged(false);

    private void AfterFilesChanged(bool structureChanged)
    {
        foreach (var d in Documents.Where(d => !d.IsDiff && !d.IsDirty && d.ChangedOnDisk).ToList())
        {
            if (File.Exists(d.FullPath)) d.Reload();
            else CloseDocument(d);
        }
        if (structureChanged) ReloadTree();
    }

    // ───────────────────────── Files ─────────────────────────

    [RelayCommand]
    private void OpenFile(FileNode? node) => Open(node, preview: false);

    /// <summary>Opening «in passing» (tree click, a result, a path in the chat): in the preview tab.</summary>
    [RelayCommand]
    private void OpenFilePreview(FileNode? node) => Open(node, preview: true);

    private void Open(FileNode? node, bool preview)
    {
        if (node is null || node.IsDirectory) return;

        var existing = Documents.FirstOrDefault(d => !d.IsDiff && string.Equals(d.FullPath, node.FullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!preview) existing.IsPreview = false; // opening it «for real» pins it as a fixed tab
            ActiveDocument = existing;
            return;
        }

        try
        {
            if (new FileInfo(node.FullPath).Length > 5_000_000)
            {
                Chat.Add(new ChatMessage(ChatRole.Info, Loc.F("{0} is larger than 5 MB; open it with another editor.", node.Name)));
                return;
            }
            var bytes = File.ReadAllBytes(node.FullPath);
            if (ProjectFiles.LooksBinary(bytes))
            {
                Chat.Add(new ChatMessage(ChatRole.Info, Loc.F("{0} is a binary file.", node.Name)));
                return;
            }
            OpenTab(EditorDocument.OpenFile(Root, node.FullPath), preview);
        }
        catch (Exception ex)
        {
            ChatFailed(Loc.F("Couldn't open {0}", node.Name), ex);
        }
    }

    /// <summary>
    /// New tab to the right of the active one (not at the end). In preview, it replaces any existing preview
    /// (if it has no changes): that way glancing at files doesn't fill the bar.
    /// </summary>
    private void OpenTab(EditorDocument doc, bool preview = false)
    {
        doc.IsPreview = preview && _settings.Current.PreviewTabs;
        // Only one preview at a time (and only of files, or only of diffs: they don't overwrite each other).
        var old = doc.IsPreview ? Documents.FirstOrDefault(d => d.IsPreview && !d.IsDirty && d.IsDiff == doc.IsDiff) : null;
        if (old is not null)
        {
            _mru.Remove(old);
            Documents[Documents.IndexOf(old)] = doc;
        }
        else
        {
            int at = ActiveDocument is { } current && Documents.IndexOf(current) is int i and >= 0 ? i + 1 : Documents.Count;
            Documents.Insert(Math.Max(at, PinnedCount), doc); // never among the pinned ones
        }
        ActiveDocument = doc;
    }

    // ───── Tabs: recent use, close several, reopen, move around ─────

    /// <summary>Tabs from most to least used (Ctrl+Tab, and which one to go to when closing).</summary>
    private readonly List<EditorDocument> _mru = [];
    // Tabs not visited yet (from the previous session) go last: that way Ctrl+Tab cycles through them too.
    public IReadOnlyList<EditorDocument> RecentDocuments => [.. _mru.Where(Documents.Contains), .. Documents.Where(d => !_mru.Contains(d))];

    /// <summary>While cycling with Ctrl+Tab, the order doesn't change (it's recorded when Ctrl is released).</summary>
    public bool SuspendRecent { get; set; }

    public void TouchRecent(EditorDocument? doc)
    {
        if (doc is null || SuspendRecent) return;
        _mru.Remove(doc);
        _mru.Insert(0, doc);
    }

    /// <summary>The closed ones, for «Reopen closed tab».</summary>
    private readonly Stack<string> _closedTabs = new();

    [RelayCommand]
    private void ReopenClosed()
    {
        while (_closedTabs.TryPop(out var path))
            if (File.Exists(path)) { Open(new FileNode(Path.GetFileName(path), path, false), preview: false); return; }
        Chat.Add(Transient(Loc.T("There are no closed tabs to reopen.")));
    }

    [RelayCommand]
    private void KeepOpen(EditorDocument? doc) { if ((doc ?? ActiveDocument) is { } d) d.IsPreview = false; }

    private int PinnedCount => Documents.TakeWhile(d => d.IsPinned).Count();

    /// <summary>Pin / unpin: pinned ones go together on the left (the newly pinned one, at their end).</summary>
    [RelayCommand]
    private void TogglePin(EditorDocument? doc)
    {
        if ((doc ?? ActiveDocument) is not { } d) return;
        int from = Documents.IndexOf(d);
        if (from < 0) return;
        d.IsPinned = !d.IsPinned;
        // Position: the last of the pinned ones when pinning; the first after the pinned ones when unpinning.
        int pinnedOthers = Documents.Count(x => x.IsPinned && x != d);
        int to = Math.Clamp(pinnedOthers, 0, Documents.Count - 1);
        if (to != from) Documents.Move(from, to);
        ActiveDocument = d;
        SaveSessionIfReady();
    }

    /// <summary>Next/previous tab in the bar's order (wrapping around).</summary>
    public void StepTab(int step)
    {
        if (Documents.Count < 2) return;
        int i = ActiveDocument is null ? 0 : Documents.IndexOf(ActiveDocument);
        ActiveDocument = Documents[((i + step) % Documents.Count + Documents.Count) % Documents.Count];
    }

    /// <summary>Ctrl+1…8: that tab; 9: the last one (as in browsers).</summary>
    public void GoToTab(int n)
    {
        if (Documents.Count == 0) return;
        ActiveDocument = n >= 9 ? Documents[^1] : n <= Documents.Count ? Documents[n - 1] : ActiveDocument;
    }

    /// <summary>
    /// Closes several at once. If any has changes, a single question («Save all / Don't save / Cancel»).
    /// </summary>
    public bool CloseMany(IEnumerable<EditorDocument> docs)
    {
        var list = docs.ToList();
        if (list.Count == 0) return true;
        var dirty = list.Where(d => d.IsDirty).ToList();
        if (dirty.Count > 0)
        {
            var r = dirty.Count == 1
                ? Views.BooDialog.AskSave(null, Loc.F("Save the changes to {0}?", dirty[0].FileName), Loc.T("If you don't save them, they're lost."))
                : Views.BooDialog.AskSave(null, Loc.F("Save {0} files?", dirty.Count), Loc.T("They have unsaved changes. If you don't save them, they're lost."),
                    Views.BooDialog.Well(Views.BooDialog.Bullets(dirty.Select(d => d.FileName), mark: "●", markBrush: "AccentText")));
            if (r == Views.SaveAnswer.Cancel) return false;
            if (r == Views.SaveAnswer.Save)
                foreach (var d in dirty) if (!TrySave(d)) { list.Remove(d); } // the one that isn't saved stays open
        }
        foreach (var d in list) RemoveTab(d);
        if (ActiveDocument is null || !Documents.Contains(ActiveDocument))
            ActiveDocument = RecentDocuments.FirstOrDefault() ?? Documents.LastOrDefault();
        SaveSessionIfReady();
        return true;
    }

    private void RemoveTab(EditorDocument doc)
    {
        if (!doc.IsDiff) { _closedTabs.Push(doc.FullPath); if (_closedTabs.Count > 30) { /* tope: se olvidan las más viejas */ var keep = _closedTabs.Take(30).Reverse().ToList(); _closedTabs.Clear(); foreach (var p in keep) _closedTabs.Push(p); } }
        _mru.Remove(doc);
        Documents.Remove(doc);
        // Its «wasn't saved» notice no longer makes sense: «Retry» would write what you decided not to save.
        if (!doc.IsDiff) Troubles.Resolve("save:" + doc.FullPath);
    }

    // Pinned ones aren't closed «in bulk»: only one by one (✕ from their menu or Ctrl+W).
    [RelayCommand] private void CloseOthers(EditorDocument? doc) => CloseMany(Documents.Where(d => d != (doc ?? ActiveDocument) && !d.IsPinned));
    [RelayCommand] private void CloseToRight(EditorDocument? doc)
    {
        int i = Documents.IndexOf(doc ?? ActiveDocument!);
        if (i >= 0) CloseMany(Documents.Skip(i + 1).Where(d => !d.IsPinned));
    }
    [RelayCommand] private void CloseSaved() => CloseMany(Documents.Where(d => !d.IsDirty && !d.IsPinned));
    [RelayCommand] private void CloseAll() => CloseMany(Documents.Where(d => !d.IsPinned));

    [RelayCommand]
    private void CloseDocument(EditorDocument? doc)
    {
        if (doc is null) return;
        if (doc.IsDirty)
        {
            var r = Views.BooDialog.AskSave(null, Loc.F("Save the changes to {0}?", doc.FileName), Loc.T("If you don't save them, they're lost."));
            if (r == Views.SaveAnswer.Cancel) return;
            if (r == Views.SaveAnswer.Save && !TrySave(doc)) return; // couldn't save: the tab stays
        }
        int i = Documents.IndexOf(doc);
        bool wasActive = ActiveDocument == doc || ActiveDocument is null;
        RemoveTab(doc);
        // When closing, go back to the one you were using before (not the one on the left).
        if (wasActive)
            ActiveDocument = RecentDocuments.FirstOrDefault() ?? (Documents.Count == 0 ? null : Documents[Math.Clamp(i - 1, 0, Documents.Count - 1)]);
        SaveSessionIfReady();
    }

    [RelayCommand]
    private void Save()
    {
        if (ActiveDocument is not { IsDiff: false } doc) return;
        TrySave(doc);
    }

    /// <summary>Files were saved (by you) or the AI changed them: full paths. To check the project.</summary>
    public event Action<IReadOnlyList<string>>? FilesSaved;

    /// <summary>Saves; if it can't, says why and offers to fix it (remove «read-only», retry). True if saved.</summary>
    public bool TrySave(EditorDocument doc)
    {
        try
        {
            if (!doc.Save(exists => Views.BooDialog.Confirm(null,
                exists ? Loc.T("The file changed outside the editor") : Loc.T("The file no longer exists"),
                exists ? Loc.F("Saving {0} will replace the changes on disk with the editor's content.", doc.FullPath)
                       : Loc.F("Create {0} again with the editor's content?", doc.FullPath),
                exists ? Loc.T("Overwrite") : Loc.T("Create again"), Loc.T("Cancel"), danger: true))) return false;
            doc.IsPreview = false; // saving means keeping it
            Troubles.Resolve("save:" + doc.FullPath);
            FilesSaved?.Invoke([doc.FullPath]);
            UsageToday.Saved();
            return true;
        }
        catch (Exception ex)
        {
            Troubles.Report(Doctor.SaveFailed(doc.FullPath, ex, () => Documents.Contains(doc) && TrySave(doc)));
            return false;
        }
    }

    /// <summary>Saves all files with unsaved changes.</summary>
    public bool TrySaveAll()
    {
        foreach (var doc in Documents.Where(d => !d.IsDiff && d.IsDirty).ToList())
            if (!TrySave(doc)) return false;
        return true;
    }

    public void SaveAll()
    {
        foreach (var doc in Documents.Where(d => d is { IsDiff: false, IsDirty: true }).ToList())
        {
            TrySave(doc);
        }
    }

    // ───────────────────────── Menu: other projects, Setup ─────────────────────────

    /// <summary>
    /// Opens another project in its own window (as in BooSight each project has its chat and its session).
    /// If it's already open, it's brought to the front.
    /// </summary>
    public void OpenProject(string folder)
    {
        folder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(folder, Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return;

        var open = Application.Current.Windows.OfType<WorkspaceWindow>()
            .FirstOrDefault(w => w.DataContext is WorkspaceViewModel vm &&
                                 string.Equals(Path.GetFullPath(vm.Root).TrimEnd(Path.DirectorySeparatorChar), folder, StringComparison.OrdinalIgnoreCase));
        if (open is not null)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var s = _settings.Current;
        s.LastProjectFolder = folder;
        _settings.Save(s);
        new WorkspaceWindow(new WorkspaceViewModel(folder, _settings, _store)).Show();
    }

    /// <summary>Create a new project (the same window as on the start screen) and open it.</summary>
    public void CreateProject(Window owner)
    {
        var window = new Views.NewProjectWindow(_settings) { Owner = owner };
        if (window.ShowDialog() == true && window.CreatedFolder is { } folder) OpenProject(folder);
    }

    public void OpenSetup(Window owner) =>
        new Views.SetupWindow(new ViewModels.SetupViewModel(_settings, _store)) { Owner = owner }.ShowDialog();

    // ───────────────────────── Search project files (box above the tree, Ctrl+P) ─────────────────────────

    private Task<List<string>>? _allFiles;

    /// <summary>All the project's files (without bin, obj, node_modules…), read once and again when the tree refreshes.</summary>
    private Task<List<string>> AllFilesAsync()
    {
        var roots = AllRoots.ToList();
        return _allFiles ??= Task.Run(() => roots.SelectMany(ProjectFiles.Enumerate).ToList());
    }

    /// <summary>
    /// Files whose name or path contains all the typed words. First those starting with it,
    /// then those that have it in the name and last those that only have it in the folder.
    /// </summary>
    public async Task<IReadOnlyList<FileSearchHit>> SearchFilesAsync(string query, int max = 200)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        var files = await AllFilesAsync();
        var extras = ExtraFolders.ToList();
        return await Task.Run(() => files
            .Select(f => (Full: f, Rel: DisplayRel(f, extras), Name: Path.GetFileName(f)))
            .Where(f => words.All(w => f.Rel.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f.Name.StartsWith(words[0], StringComparison.OrdinalIgnoreCase) ? 0
                        : f.Name.Contains(words[0], StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(f => f.Rel.Length)
            .ThenBy(f => f.Rel, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(f => new FileSearchHit(new FileNode(f.Name, f.Full, false), Path.GetDirectoryName(f.Rel) ?? ""))
            .ToList());
    }

    /// <summary>
    /// The search results as a tree: each file inside its folder, with folders expanded
    /// and only what matches. Folders that only lead to another folder are joined («src / Api / Endpoints»).
    /// </summary>
    public async Task<(IReadOnlyList<FileNode> Roots, int Count)> SearchTreeAsync(string query)
    {
        var hits = await SearchFilesAsync(query);
        var extras = ExtraFolders.ToList();
        var roots = new List<FileNode>();
        var folders = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase);

        IList<FileNode> ChildrenOf(string relFolder)
        {
            if (relFolder.Length == 0) return roots;
            if (folders.TryGetValue(relFolder, out var existing)) return existing.Children;
            var parent = ChildrenOf(Path.GetDirectoryName(relFolder) ?? "");
            var full = FullOfDisplay(relFolder, extras);
            var node = FileNode.SearchFolder(Path.GetFileName(relFolder), full,
                ProjectOf(full)?.Tint, isRoot: extras.Count > 0 && !relFolder.Contains(Path.DirectorySeparatorChar));
            parent.Add(node);
            folders[relFolder] = node;
            return node.Children;
        }

        foreach (var hit in hits) ChildrenOf(hit.Folder).Add(hit.Node);

        void Tidy(IList<FileNode> nodes)
        {
            foreach (var n in nodes.Where(n => n.IsDirectory))
            {
                while (n.Children is [{ IsDirectory: true }]) n.MergeWithOnlyChild();
                Tidy(n.Children);
            }
            // Like in the tree: folders first, then files, by name.
            var sorted = nodes.OrderBy(n => n.IsDirectory ? 0 : 1).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
            nodes.Clear();
            foreach (var n in sorted) nodes.Add(n);
        }
        Tidy(roots);
        return (roots, hits.Count);
    }

    [RelayCommand]
    private void ReloadTree()
    {
        _allFiles = null; // the search rereads the folders
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(IEnumerable<FileNode> nodes)
        {
            foreach (var n in nodes.Where(n => n.IsExpanded)) { expanded.Add(n.FullPath); Collect(n.Children); }
        }
        Collect(Tree);
        // The roots (with several folders) show expanded, except those you collapsed.
        foreach (var n in Tree.Where(n => n.IsWorkspaceRoot && !n.IsExpanded)) _collapsedRoots.Add(n.FullPath);
        foreach (var n in Tree.Where(n => n.IsWorkspaceRoot && n.IsExpanded)) _collapsedRoots.Remove(n.FullPath);

        Tree.Clear();
        if (ExtraFolders.Count == 0)
            foreach (var n in FileNode.ReadChildren(Root)) Tree.Add(n);
        else
        {
            // With several folders, each one is a tree root.
            Tree.Add(new FileNode(ProjectName, Root, true) { IsWorkspaceRoot = true });
            // Each project with its colour (root, folders and guide); the workspace folder (the map), uncoloured.
            int i = 0;
            foreach (var f in ExtraFolders)
                Tree.Add(new FileNode(Path.GetFileName(f), f, true) { IsWorkspaceRoot = true, IsExtraRoot = true, ProjectTint = $"p{i++ % 7}" });
            foreach (var r in Tree.Where(r => !_collapsedRoots.Contains(r.FullPath))) expanded.Add(r.FullPath);
        }

        void Restore(IEnumerable<FileNode> nodes)
        {
            foreach (var n in nodes.Where(n => expanded.Contains(n.FullPath)).ToList())
            {
                n.IsExpanded = true;
                Restore(n.Children);
            }
        }
        Restore(Tree);
    }

    private readonly HashSet<string> _collapsedRoots = new(StringComparer.OrdinalIgnoreCase);

    // ───────────────────────── Several folders in a project (e.g. Shop + its microservices) ─────────────────────────

    /// <summary>This workspace's projects: tree, search, changes and the AI. Empty in a normal project.</summary>
    public ObservableCollection<string> ExtraFolders { get; } = [];
    public bool HasExtraFolders => ExtraFolders.Count > 0;

    /// <summary>Is it a workspace (a BooSight project grouping several projects)?</summary>
    public bool IsSpace { get; }

    /// <summary>Under the name: the folder, or in a workspace how many projects it has.</summary>
    public string ProjectSubtitle => IsSpace ? Loc.F("Space · {0} projects", ExtraFolders.Count) : Root;

    public string AddFolderLabel => IsSpace ? Loc.T("Add project to the space…") : Loc.T("Join with another project…");
    public string AddFolderTip => IsSpace
        ? Loc.T("Another project of the system (microservice, front end, gateway…): it shows up here and the AI can work on it")
        : Loc.T("Creates a new space with this project and another one (e.g. a microservice) to see and work on them together");

    /// <summary>The main folder and the added ones.</summary>
    public IEnumerable<string> AllRoots => ExtraFolders.Prepend(Root);

    /// <summary>Each project with the name AIs register it under (in a workspace, the inner ones too).</summary>
    public IEnumerable<(string Name, string Root)> NamedRoots =>
        ExtraFolders.Select(f => (Path.GetFileName(f.TrimEnd(Path.DirectorySeparatorChar)), f)).Prepend((ProjectName, Root));

    /// <summary>Which project folder a file belongs to (null if none).</summary>
    public string? RootOf(string fullPath) =>
        ExtraFolders.FirstOrDefault(r => ProjectFiles.IsInside(r, fullPath)) ?? (ProjectFiles.IsInside(Root, fullPath) ? Root : null);

    /// <summary>Adds a project to this workspace. Returns why it couldn't, or null if it was added.</summary>
    public string? AddFolder(string folder)
    {
        if (!IsSpace) return Loc.T("Only spaces have several projects.");
        folder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
        var name = Path.GetFileName(folder);
        if (!Directory.Exists(folder)) return Loc.T("That folder doesn't exist.");
        if (AllRoots.Any(r => string.Equals(Path.GetFullPath(r).TrimEnd(Path.DirectorySeparatorChar), folder, StringComparison.OrdinalIgnoreCase)))
            return Loc.F("{0} is already in the project.", name);
        if (ProjectFiles.IsInside(Root, folder)) return Loc.F("{0} is already inside {1}: it shows in the tree.", name, ProjectName);
        if (ProjectFiles.IsInside(folder, Root)) return Loc.F("{0} contains all of {1}: better open it as a project (File › Open project).", name, ProjectName);
        if (ExtraFolders.FirstOrDefault(r => ProjectFiles.IsInside(r, folder) || ProjectFiles.IsInside(folder, r)) is { } overlap)
            return Loc.F("{0} overlaps with {1}, which is already in the project.", name, Path.GetFileName(overlap));

        ExtraFolders.Add(folder);
        FoldersChanged();
        Chat.Add(Transient(Loc.F("Added {0} to the space: it shows in the tree and in search, and the AI can work on it from this chat.", name)));
        return null;
    }

    public void RemoveFolder(string folder)
    {
        var match = ExtraFolders.FirstOrDefault(r => string.Equals(r, folder, StringComparison.OrdinalIgnoreCase));
        if (match is null) return;
        ExtraFolders.Remove(match);
        _collapsedRoots.Remove(match);
        FoldersChanged();
        Chat.Add(Transient(Loc.F("{0} is no longer part of the space (the project stays in its folder, unchanged).", Path.GetFileName(match))));
    }

    private void FoldersChanged()
    {
        LabelDocuments();
        try { ProjectSpace.SaveFolders(Root, ExtraFolders); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ChatFailed(Loc.T("Couldn't save the space's list"), ex);
        }
        OnPropertyChanged(nameof(HasExtraFolders));
        OnPropertyChanged(nameof(ProjectSubtitle));
        ReloadTree();
        _ = RefreshCodeTodosAsync();
        SaveSessionIfReady();
    }

    /// <summary>In a workspace: which project a file belongs to (name, colour and path inside it). Outside a workspace, null.</summary>
    public (string Name, string? Tint, string Rel)? ProjectOf(string fullPath)
    {
        if (!IsSpace) return null;
        for (int i = 0; i < ExtraFolders.Count; i++)
            if (ProjectFiles.IsInside(ExtraFolders[i], fullPath))
                return (Path.GetFileName(ExtraFolders[i]), $"p{i % 7}", Path.GetRelativePath(ExtraFolders[i], fullPath));
        return (ProjectName, null, Path.GetRelativePath(Root, fullPath));
    }

    /// <summary>
    /// Tabs: their project (in a workspace) and, if several share a name (Program.cs, appsettings.json…),
    /// what tells them apart: the project if it's a different one and the nearest folder they don't share.
    /// </summary>
    private void LabelDocuments()
    {
        foreach (var d in Documents)
        {
            var p = ProjectOf(d.FullPath);
            d.Project = p?.Name;
            d.ProjectBrush = Themes.ThemeManager.TintBrush(p?.Tint);
            d.DisplayPath = p is { } x ? $"{x.Name} › {x.Rel.Replace('\\', '/')}" : d.RelPath.Replace('\\', '/');
        }
        foreach (var g in Documents.GroupBy(d => d.FileName, StringComparer.OrdinalIgnoreCase))
        {
            var docs = g.ToList();
            bool clash = docs.Select(d => d.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            foreach (var d in docs) d.Hint = clash ? HintFor(d, docs) : null;
        }
    }

    private static string HintFor(EditorDocument d, List<EditorDocument> group)
    {
        static List<string> Dirs(string full) =>
            (Path.GetDirectoryName(full) ?? "").Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Reverse().ToList();
        static string Suffix(List<string> dirs, int n) => string.Join("/", dirs.Take(n).Reverse());

        var others = group.Where(o => !string.Equals(o.FullPath, d.FullPath, StringComparison.OrdinalIgnoreCase)).ToList();
        var parts = new List<string>();
        if (d.Project is { } project && others.Any(o => o.Project != project)) parts.Add(project);
        var sameProject = others.Where(o => o.Project == d.Project).ToList();
        if (sameProject.Count > 0)
        {
            var mine = Dirs(d.FullPath);
            for (int n = 1; n <= mine.Count; n++)
            {
                var s = Suffix(mine, n);
                if (sameProject.All(o => !string.Equals(Suffix(Dirs(o.FullPath), n), s, StringComparison.OrdinalIgnoreCase)))
                {
                    // «Shop.OrdersService.API» and «Shop.OrdersService.Consumers» → «API» and «Consumers»: drop what they share.
                    if (n == 1) s = WithoutSharedDots(s, sameProject.Select(o => Dirs(o.FullPath).FirstOrDefault() ?? ""));
                    parts.Add(s);
                    break;
                }
            }
        }
        return string.Join(" › ", parts);
    }

    private static string WithoutSharedDots(string name, IEnumerable<string> others)
    {
        var mine = name.Split('.');
        int shared = mine.Length - 1; // at least one piece remains
        foreach (var o in others)
        {
            var t = o.Split('.');
            int k = 0;
            while (k < shared && k < t.Length && string.Equals(t[k], mine[k], StringComparison.OrdinalIgnoreCase)) k++;
            shared = k;
        }
        return shared > 0 ? string.Join('.', mine[shared..]) : name;
    }

    /// <summary>Changes card: each file with its project (in a workspace) and the path inside it.</summary>
    private ChangeSet LabelChanges(ChangeSet set)
    {
        foreach (var row in set.Changes)
        {
            var p = ProjectOf(Path.GetFullPath(row.Change.FullPath));
            row.Project = p?.Name;
            row.ProjectBrush = Themes.ThemeManager.TintBrush(p?.Tint) ?? Application.Current.TryFindResource("TextDim") as System.Windows.Media.Brush;
            row.ShortPath = p?.Rel;
        }
        return set;
    }

    /// <summary>
    /// Path for display: relative to the project; with several folders, starting with its folder's name
    /// («Shop_OrdersService\Services\Orders.cs»).
    /// </summary>
    private string DisplayRel(string fullPath, IReadOnlyList<string> extras)
    {
        if (extras.Count == 0) return Path.GetRelativePath(Root, fullPath);
        var root = extras.FirstOrDefault(r => ProjectFiles.IsInside(r, fullPath)) ?? Root;
        return Path.Combine(Path.GetFileName(root), Path.GetRelativePath(root, fullPath));
    }

    /// <summary>The reverse of <see cref="DisplayRel"/> for a folder.</summary>
    private string FullOfDisplay(string rel, IReadOnlyList<string> extras)
    {
        if (extras.Count == 0) return Path.Combine(Root, rel);
        var first = rel.Split(Path.DirectorySeparatorChar)[0];
        var root = extras.Prepend(Root).FirstOrDefault(r => string.Equals(Path.GetFileName(r), first, StringComparison.OrdinalIgnoreCase)) ?? Root;
        return Path.Combine(root, rel.Length > first.Length ? rel[(first.Length + 1)..] : "");
    }

    private string? _foldersNoted; // which folders the AI has already been told about, and in which conversation

    /// <summary>
    /// With added folders, the AI knows (once per conversation, ~25 tokens; again if they change):
    /// it works in the main one and can read and edit in the others (Claude Code and Codex with --add-dir).
    /// </summary>
    private string WithFolders(string prompt)
    {
        if (prompt.StartsWith('/') || ExtraFolders.Count == 0) return prompt;
        var list = string.Join(", ", ExtraFolders.Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/')));
        var key = _active.Id + "|" + list;
        if (_foldersNoted == key && _provider is not GenericCliProvider) return prompt;
        _foldersNoted = key;
        return prompt + $"\n\n[BooSight · this workspace has the projects {list}: you can read and edit in all of them (the map is in CLAUDE.md).]";
    }

    // ───────────────────────── Connection to BooSight ─────────────────────────

    private void RefreshBooStatus()
    {
        var mcp = Path.Combine(Root, ".mcp.json");
        IsConnectedToBoo = File.Exists(mcp) && File.ReadAllText(mcp).Contains($"\"{AgentInstructions.ServerName}\"");
    }

    [RelayCommand]
    private void ConnectToBoo()
    {
        try
        {
            ProjectConnector.Connect(Root, _settings.Current);
            RefreshBooStatus();
            ReloadTree();
            Chat.Add(new ChatMessage(ChatRole.Info, Loc.T("Project connected to BooSight: agents will explain their decisions here.")));
        }
        catch (Exception ex)
        {
            ChatFailed(Loc.T("Couldn't connect the project"), ex);
        }
    }

    // ───────────────────────── Tasks: yours and the code's TODOs ─────────────────────────

    /// <summary>Your tasks for this project: pending ones first, done ones at the end.</summary>
    public ObservableCollection<ManualTask> Tasks { get; } = [];

    /// <summary>The TODO, FIXME, HACK and XXX in code comments.</summary>
    public ObservableCollection<TodoHit> CodeTodos { get; } = [];

    /// <summary>What shows on the Tasks button: your pending ones + the code's.</summary>
    [ObservableProperty] public partial int PendingTaskCount { get; set; }
    [ObservableProperty] public partial int MyPendingCount { get; set; }
    [ObservableProperty] public partial int DoneTaskCount { get; set; }
    [ObservableProperty] public partial int CodeTodoTotal { get; set; }
    [ObservableProperty] public partial bool IsScanningTodos { get; set; }

    private CancellationTokenSource? _todoScan;

    private void LoadTasks()
    {
        foreach (var t in TaskStore.Load(Root).OrderBy(t => t.Done)) Track(t);
        UpdateTaskCounts();
    }

    private void Track(ManualTask t, int? index = null)
    {
        t.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ManualTask.Done))
            {
                PlaceByState(t);
                // If you untick it, «the AI ticked it off» no longer applies
                if (!t.Done) { t.ClosedBy = null; t.ClosedAt = null; t.ClosedPrompt = null; t.ClosedConversation = null; t.ClosedNote = null; }
            }
            UpdateTaskCounts();
            TaskStore.Save(Root, Tasks);
        };
        if (index is { } i) Tasks.Insert(i, t); else Tasks.Add(t);
    }

    /// <summary>Ticking it moves it down to the first done one; unticking moves it up to the end of the pending ones.</summary>
    private void PlaceByState(ManualTask t)
    {
        int from = Tasks.IndexOf(t);
        if (from < 0) return;
        Tasks.RemoveAt(from);
        Tasks.Insert(Tasks.TakeWhile(x => !x.Done).Count(), t);
    }

    private void UpdateTaskCounts()
    {
        MyPendingCount = Tasks.Count(t => !t.Done);
        DoneTaskCount = Tasks.Count - MyPendingCount;
        PendingTaskCount = MyPendingCount + CodeTodoTotal;
    }

    partial void OnCodeTodoTotalChanged(int value)
    {
        UpdateTaskCounts();
        OnPropertyChanged(nameof(CodeTodosTruncated));
    }

    /// <summary>There are more than are shown.</summary>
    public bool CodeTodosTruncated => CodeTodoTotal > CodeTodoScanner.MaxTodos;

    /// <summary>Adds a new task (at the very top). With a file, it's linked to that line.</summary>
    public void AddTask(string text, string? fullPath = null, int? line = null)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        var rel = fullPath is null ? null : Path.GetRelativePath(Root, fullPath);
        Track(new ManualTask { Text = text, File = rel, Line = rel is null ? null : line }, 0);
        UpdateTaskCounts();
        TaskStore.Save(Root, Tasks);
    }

    public void RemoveTask(ManualTask t)
    {
        if (!Tasks.Remove(t)) return;
        UpdateTaskCounts();
        TaskStore.Save(Root, Tasks);
    }

    public void ClearDoneTasks()
    {
        foreach (var t in Tasks.Where(t => t.Done).ToList()) Tasks.Remove(t);
        UpdateTaskCounts();
        TaskStore.Save(Root, Tasks);
    }

    // ───── The AI ticks off your tasks when its work completes them ─────

    /// <summary>The last view chosen in BooSight's browser (remembered between sessions).</summary>
    public (string Device, bool Emulate) BrowserView
    {
        get => (_settings.Current.BrowserDevice, _settings.Current.BrowserEmulate);
        set
        {
            var s = _settings.Current;
            s.BrowserDevice = value.Device;
            s.BrowserEmulate = value.Emulate;
            _settings.Save(s);
        }
    }

    /// <summary>Chat width you left by dragging the splitter (null = automatic). Saved in the settings.</summary>
    public double? ChatWidth
    {
        get => _settings.Current.ChatWidth;
        set
        {
            var s = _settings.Current;
            s.ChatWidth = value;
            _settings.Save(s);
        }
    }

    /// <summary>Whether the AI ticks off tasks by itself (saved in BooSight's settings).</summary>
    public bool AutoCompleteTasks
    {
        get => _settings.Current.AutoCompleteTasks;
        set
        {
            var s = _settings.Current;
            if (s.AutoCompleteTasks == value) return;
            s.AutoCompleteTasks = value;
            _settings.Save(s);
            OnPropertyChanged();
        }
    }

    // The tasks sent in this turn (T1, T2…) and your message, to know which to tick off and with what.
    private Dictionary<string, ManualTask> _turnTasks = [];
    private string? _turnText;

    private const int MaxTasksInPrompt = 20;

    /// <summary>
    /// Adds your pending tasks (short) to the message and how to report when one is done. Only if there are pending ones
    /// and it's turned on: ~50 tokens + ~15 per task. «/» commands go as is.
    /// </summary>
    private string WithTasks(string prompt, string text)
    {
        _turnTasks = [];
        _turnText = text;
        if (prompt.StartsWith("/clear", StringComparison.OrdinalIgnoreCase) || prompt.StartsWith("/compact", StringComparison.OrdinalIgnoreCase))
            ForgetPromptExtras(); // the AI starts from scratch: the next message tells it the tasks and the page again
        if (!AutoCompleteTasks || prompt.StartsWith('/')) return prompt;
        var pending = Tasks.Where(t => !t.Done).Take(MaxTasksInPrompt).ToList();
        if (pending.Count == 0) { _sentTasks = null; return prompt; }

        // Only each task's title (the first line, short) and never a username or password written down in it.
        var block = new System.Text.StringBuilder();
        for (int i = 0; i < pending.Count; i++)
        {
            var key = $"T{i + 1}";
            _turnTasks[key] = pending[i];
            var title = TaskTitleForAi(pending[i].Text, out bool hidden);
            if (hidden && _warnedSecretTasks.Add(pending[i].Id))
                Chat.Add(Transient(Loc.F("🔒 The task “{0}” seems to contain a username or a password: the AI only gets the title, with that hidden.", title)));
            block.Append($"\n{key}: {title}");
        }
        // If they haven't changed since this conversation's last message, they're not repeated: the AI already has them.
        var now = block.ToString();
        if (now == _sentTasks && KeepsContext) return prompt;
        _sentTasks = now;
        return prompt + "\n\n[BooSight · my pending tasks (don't do them unless I ask):" + now +
               "\nIf an answer of yours completes one (not halfway), add at the end: [[tarea-hecha:T1 | what you did]]]";
    }

    // What the AI was last told about tasks and the browser in this conversation (so it isn't repeated in every message).
    private string? _sentTasks, _sentBrowserPage;
    private bool _sentBrowserHelp;
    private readonly HashSet<string> _warnedSecretTasks = [];

    /// <summary>The AI no longer has what it was told (new conversation, /clear, compacted, another process): repeat it.</summary>
    private void ForgetPromptExtras()
    {
        _sentTasks = _sentBrowserPage = null;
        _sentBrowserHelp = false;
    }

    /// <summary>Does the AI remember earlier messages? Generic CLIs start from scratch on every message.</summary>
    private bool KeepsContext => _provider is not GenericCliProvider;

    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?i)\b(usuario|user(name)?|usr|login|pass(word|wd)?|pwd|contraseña|clave|token|secret|api[ _-]?key)\b(\s*[:=]\s*)(\S+)")]
    private static partial System.Text.RegularExpressions.Regex SecretPair();

    internal static string MaskChatSecrets(string text) => SecretPair().Replace(text, m => m.Groups[1].Value + m.Groups[4].Value + "•••");

    /// <summary>The task's first line, short, with anything that looks like a username, password or key masked.</summary>
    internal static string TaskTitleForAi(string text, out bool hidden)
    {
        var first = text.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        bool masked = false;
        bool rest = SecretPair().IsMatch(text);
        first = SecretPair().Replace(first, m => { masked = true; return m.Groups[1].Value + m.Groups[4].Value + "•••"; });
        if (first.Length > 80) first = first[..77] + "…";
        hidden = masked || rest;
        return first;
    }

    /// <summary>
    /// If a page is open in BooSight's browser in this project, the AI knows without being told: which page,
    /// on which device, and that it can see it with its browser_* tools (~30 tokens). Only with AIs that have them:
    /// Claude Code and Codex (through BooSight's MCP server) and API ones (BooSight gives them directly). Generic CLIs don't.
    /// </summary>
    private string WithBrowser(string prompt)
    {
        if (prompt.StartsWith('/') || _provider is GenericCliProvider || BooBrowsers.ForRoot(Root) is not { HasPage: true } view) return prompt;
        // Only when the page or the device changes; the tips, once per conversation.
        var page = view.CurrentUrl + " · " + view.DeviceDescription;
        if (page == _sentBrowserPage && KeepsContext) return prompt;
        _sentBrowserPage = page;
        var text = Loc.F("\n\n[BooSight · I have {0} open in the BooSight browser ({1}).", view.CurrentUrl, view.DeviceDescription);
        if (!_sentBrowserHelp)
        {
            _sentBrowserHelp = true;
            text += Loc.T(" To check that something shows up or works, use browser_text (cheap); browser_screenshot only to judge the design.") +
                    Loc.T(" If you touch design or anything responsive, also check it as ipad and iphone with browser_device and go back to desktop when you're done.");
        }
        return prompt + text + "]";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\[\[\s*tarea-hecha\s*:\s*(T\d+)\s*(?:\|\s*([^\]]*?))?\s*\]\]")]
    private static partial System.Text.RegularExpressions.Regex TaskMark();

    /// <summary>Removes the [[tarea-hecha:Tn]] markers from the AI's text and ticks off those tasks. Returns the clean text.</summary>
    private string TakeTaskMarks(string text, out List<ManualTask> done)
    {
        done = [];
        if (!text.Contains("[[", StringComparison.Ordinal)) return text;
        var closed = done;
        var clean = TaskMark().Replace(text, m =>
        {
            if (_turnTasks.TryGetValue(m.Groups[1].Value, out var t) && !t.Done)
            {
                t.ClosedBy = SelectedProvider?.Name ?? Loc.T("the AI");
                t.ClosedAt = DateTime.Now;
                t.ClosedPrompt = _turnText;
                t.ClosedConversation = _active.Id;
                t.ClosedNote = m.Groups[2].Success && m.Groups[2].Value.Trim() is { Length: > 0 } note ? note : null;
                t.Done = true;
                closed.Add(t);
            }
            return "";
        }).TrimEnd();
        return clean;
    }

    /// <summary>
    /// Goes to the conversation where the AI ticked off the task and returns your message from then (to show it),
    /// or null if it no longer exists or the AI is working in another.
    /// </summary>
    public ChatMessage? GoToTaskOrigin(ManualTask t)
    {
        if (t.ClosedConversation is not { } id) return null;
        if (id != _active.Id)
        {
            if (IsBusy || _conversations.FirstOrDefault(c => c.Id == id) is not { } target) return null;
            SaveSession();
            ShowConversation(target);
            SaveSession();
        }
        return Chat.OfType<ChatMessage>().LastOrDefault(m => m.Role == ChatRole.User && m.Text == t.ClosedPrompt);
    }

    /// <summary>Searches the code's TODOs again (in the background; if it was already searching, starts over).</summary>
    public async Task RefreshCodeTodosAsync()
    {
        _todoScan?.Cancel();
        var cts = _todoScan = new CancellationTokenSource();
        IsScanningTodos = true;
        try
        {
            var root = Root;
            var extras = ExtraFolders.ToList();
            var (hits, total) = await Task.Run(() =>
            {
                var (h, t) = CodeTodoScanner.Scan(root, cts.Token);
                foreach (var extra in extras)
                {
                    var (eh, et) = CodeTodoScanner.Scan(extra, cts.Token);
                    var name = Path.GetFileName(extra);
                    h.AddRange(eh.Select(x => x with { RelPath = Path.Combine(name, x.RelPath) }));
                    t += et;
                }
                return (h, t);
            }, cts.Token);
            if (cts.IsCancellationRequested) return;
            CodeTodos.Clear();
            foreach (var h in hits) CodeTodos.Add(h);
            CodeTodoTotal = total;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_todoScan == cts) IsScanningTodos = false;
        }
    }

    [RelayCommand]
    private async Task ConfigureApis()
    {
        var win = new Views.ApiEndpointsWindow(_settings) { Owner = Application.Current.Windows.OfType<WorkspaceWindow>().FirstOrDefault(w => w.DataContext == this) };
        if (win.ShowDialog() == true) await LoadProvidersAsync();
    }

    /// <summary>The local models store: to use BooSight without a subscription.</summary>
    [RelayCommand]
    private void OpenModelStore()
    {
        var owner = Application.Current.Windows.OfType<WorkspaceWindow>().FirstOrDefault(w => w.DataContext == this);
        new Views.ModelStoreWindow(async _ => await LoadProvidersAsync(), id =>
        {
            if (IsBusy) return;
            SelectedProvider = Providers.FirstOrDefault(p => string.Equals(p.Name, $"Ollama · {id}", StringComparison.OrdinalIgnoreCase)) ?? SelectedProvider;
        }) { Owner = owner }.Show();
    }

    [RelayCommand]
    private async Task ConfigureAgents()
    {
        var win = new Views.CliAgentsWindow(_settings) { Owner = Application.Current.Windows.OfType<WorkspaceWindow>().FirstOrDefault(w => w.DataContext == this) };
        win.ShowDialog();
        // Always: even if cancelled, an agent may have been installed or signed in from the window.
        await LoadProvidersAsync();
    }
}
