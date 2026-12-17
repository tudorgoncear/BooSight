using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Boo.Models;
using Boo.Services;
using Boo.Views;

namespace Boo.ViewModels;

public sealed partial class ProjectItem : ObservableObject
{
    public required string Name { get; init; }
    public bool IsAll { get; init; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CountText))] public partial int Count { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(UnreadText))] public partial int Unread { get; set; }

    /// <summary>«6 explanations» (under the name, so it's clear what the number is).</summary>
    public string CountText => Count == 1 ? Loc.T("1 explanation") : Loc.F("{0} explanations", Count);

    /// <summary>«1 new» / «3 new»: the ones you haven't read yet.</summary>
    public string UnreadText => Unread == 1 ? Loc.T("1 new") : Loc.F("{0} new@@f", Unread);

    /// <summary>What the screen reader reads in the list (otherwise, the class name).</summary>
    public override string ToString() => Unread > 0 ? $"{Name}, {CountText}, {UnreadText}" : $"{Name}, {CountText}";
}

public sealed record CategoryFilter(string? Key, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly ExplanationStore _store;
    private readonly SettingsStore _settings;

    /// <summary>The settings (the command palette changes them: Vim, theme, import from VS Code…).</summary>
    public SettingsStore Settings => _settings;

    /// <summary>The explanations (to search them, e.g. from tests).</summary>
    public ExplanationStore Store => _store;
    private readonly ProjectItem _all = new() { Name = Loc.T("All explanations"), IsAll = true };

    public MainViewModel(ExplanationStore store, SettingsStore settings)
    {
        _store = store;
        _settings = settings;

        Explanations = CollectionViewSource.GetDefaultView(_store.Items);
        Explanations.Filter = Filter;

        CategoryFilters = [new CategoryFilter(null, Loc.T("All categories")), .. Categories.All.Select(c => new CategoryFilter(c.Key, c.Label))];
        LayerFilters = [new CategoryFilter(null, Loc.T("All layers")), .. Layers.All.Where(l => l.Key != "sin-indicar").Select(l => new CategoryFilter(l.Key, l.Label))];
        SelectedLayer = LayerFilters[0];
        SearchText = "";
        QuestionText = "";
        ServerStatus = Loc.T("Starting server…");
        FollowLive = true;
        SystemNotifications = settings.Current.SystemNotifications;
        // Changed in Settings: applies now (before, only after reopening BooSight).
        settings.Changed += () => Application.Current?.Dispatcher.InvokeAsync(() => SystemNotifications = _settings.Current.SystemNotifications);
        // A Windows notification was clicked: BooSight to the front with that explanation.
        SystemNotifier.Activated += id => Application.Current?.Dispatcher.InvokeAsync(() => ShowExplanationFromNotification(id));
        SelectedCategory = CategoryFilters[0];

        Projects.Add(_all);
        SelectedProject = _all;

        _store.Items.CollectionChanged += (_, _) => RefreshProjects();
        _store.ExplanationAdded += OnExplanationAdded;
        _store.ExplanationUpdated += OnExplanationUpdated;
        Attention.Changed += () => Application.Current?.Dispatcher.InvokeAsync(RefreshAttention);
        RefreshAttention();
        RefreshProjects();

        // At startup: the last project you looked at (or the last one opened in the editor) and its most recent explanation.
        var last = settings.Current.LastViewedProject
                   ?? (settings.Current.LastProjectFolder is { } folder ? System.IO.Path.GetFileName(folder) : null);
        SelectedProject = Projects.FirstOrDefault(p => !p.IsAll && string.Equals(p.Name, last, StringComparison.OrdinalIgnoreCase)) ?? _all;
        SelectLatest();
        Start = new StartViewModel(settings, OpenWorkspaceAt, () => ProjectConnectFlow.Run(_settings));
        IsHome = true;
        _initialized = true;
    }

    private readonly bool _initialized;

    // ───────────────────────── Home (start screen) / Explanations ─────────────────────────

    /// <summary>The start screen: open recent, create project, release notes.</summary>
    public StartViewModel Start { get; }

    /// <summary>The start screen is shown (true) or the explanations (false). On opening BooSight, home.</summary>
    [ObservableProperty] public partial bool IsHome { get; set; }

    /// <summary>«Chat with the AI» takes the right side (instead of Home). Going to Home or Explanations removes it.</summary>
    [ObservableProperty] public partial bool IsChat { get; set; }

    /// <summary>The start screen is visible: you're on Home and not in the chat.</summary>
    public bool ShowStart => IsHome && !IsChat && !IsGlossary;

    partial void OnIsChatChanged(bool value) => OnPropertyChanged(nameof(ShowStart));

    partial void OnIsHomeChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowStart));
        if (!value) { IsChat = false; IsGlossary = false; } // to the explanations (or to one from a notice): the chat steps aside
        if (value) Start.RefreshRecent(); // on coming back, recent projects up to date
        else MarkRead(Selected); // now the selected one does show
    }

    [RelayCommand]
    private void ShowHome()
    {
        IsGlossary = false;
        IsChat = false;
        IsHome = true;
    }

    /// <summary>The chat with the AI, inside this window (the main window puts it in place).</summary>
    [RelayCommand]
    private void ShowChat()
    {
        IsGlossary = false;
        IsHome = true; // underneath, Home: that way «Explanations» stays available in the rail
        IsChat = true;
    }

    [RelayCommand]
    private void ShowExplanations() => IsHome = false;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowStart))]
    public partial bool IsGlossary { get; set; }

    [RelayCommand]
    private void ShowGlossary()
    {
        IsChat = false;
        IsHome = true;
        IsGlossary = true;
    }

    /// <summary>
    /// Opens a folder in the editor with chat (in its own window). If it's already open, brings it to the front.
    /// Remembered as the last project.
    /// </summary>
    public void OpenWorkspaceAt(string folder)
    {
        folder = System.IO.Path.GetFullPath(folder).TrimEnd(System.IO.Path.DirectorySeparatorChar);
        var open = Application.Current.Windows.OfType<Workspace.WorkspaceWindow>()
            .FirstOrDefault(w => w.DataContext is Workspace.WorkspaceViewModel vm &&
                                 string.Equals(System.IO.Path.GetFullPath(vm.Root).TrimEnd(System.IO.Path.DirectorySeparatorChar), folder,
                                     StringComparison.OrdinalIgnoreCase));
        if (open is not null)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }

        var s = _settings.Current;
        s.LastProjectFolder = folder;
        _settings.Save(s);
        new Workspace.WorkspaceWindow(new Workspace.WorkspaceViewModel(folder, _settings, _store)).Show();
    }

    /// <summary>The 5 most recent explanations of what's being viewed (summary when none is selected).</summary>
    public IReadOnlyList<Explanation> Recent => Explanations.Cast<Explanation>().Take(5).ToList();

    public string RecentTitle => SelectedProject is { IsAll: false } p ? Loc.F("Latest in {0}", p.Name) : Loc.T("Latest across all projects");

    private void SelectLatest()
    {
        // Chosen by BooSight, not by you: it doesn't count as «you opened it» or get marked read until it's seen.
        _autoSelecting = _selectingLatest = true;
        try { Selected = Explanations.Cast<Explanation>().FirstOrDefault(); }
        finally { _autoSelecting = _selectingLatest = false; }
        OnPropertyChanged(nameof(Recent));
    }

    public ICollectionView Explanations { get; }
    public ObservableCollection<ProjectItem> Projects { get; } = [];
    public IReadOnlyList<CategoryFilter> CategoryFilters { get; }
    public IReadOnlyList<CategoryFilter> LayerFilters { get; }

    [ObservableProperty] public partial CategoryFilter? SelectedLayer { get; set; }
    partial void OnSelectedLayerChanged(CategoryFilter? value) => RefreshFilters();

    public string McpUrl => AgentInstructions.McpUrl(_settings.Current.Port);
    public string WindowTitle => UnreadCount > 0 ? $"({UnreadCount}) BooSight" : "BooSight";

    [ObservableProperty] public partial ProjectItem? SelectedProject { get; set; }
    [ObservableProperty] public partial CategoryFilter? SelectedCategory { get; set; }
    [ObservableProperty] public partial string SearchText { get; set; }
    [ObservableProperty] public partial bool FollowLive { get; set; }

    /// <summary>Windows notices when an explanation arrives (checkbox next to «Follow live»).</summary>
    [ObservableProperty] public partial bool SystemNotifications { get; set; }

    partial void OnSystemNotificationsChanged(bool value)
    {
        if (_settings.Current.SystemNotifications == value) return;
        var s = _settings.Current;
        s.SystemNotifications = value;
        _settings.Save(s);
    }

    /// <summary>Opens an explanation in the main window (from the editor's «blame of the why»).</summary>
    public void ShowExplanation(string id) => ShowExplanationFromNotification(id);

    /// <summary>From a notification: main window to the front, on «Explanations», with that explanation open.</summary>
    private void ShowExplanationFromNotification(string id)
    {
        if (Application.Current?.MainWindow is { } main)
        {
            if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
            main.Show();
            main.Activate();
        }
        IsHome = false;
        if (_store.Items.FirstOrDefault(x => x.Id == id) is not { } e) return;
        if (SelectedProject is { IsAll: false } p && !string.Equals(p.Name, e.Project, StringComparison.OrdinalIgnoreCase))
            SelectedProject = Projects.FirstOrDefault(x => !x.IsAll && string.Equals(x.Name, e.Project, StringComparison.OrdinalIgnoreCase)) ?? _all;
        if (!Filter(e)) ClearFilters();
        Selected = e;
    }
    [ObservableProperty] public partial bool ServerRunning { get; set; }
    [ObservableProperty] public partial string ServerStatus { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial int UnreadCount { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AskQuestionCommand), nameof(CopyCodeCommand), nameof(DeleteCommand))]
    public partial Explanation? Selected { get; set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AskQuestionCommand))]
    public partial string QuestionText { get; set; }

    public void SetServerRunning()
    {
        ServerRunning = true;
        ServerStatus = Loc.F("Listening · {0}", McpUrl);
    }

    public void SetServerError(string message)
    {
        ServerRunning = false;
        ServerStatus = message;
    }

    partial void OnSelectedProjectChanged(ProjectItem? value)
    {
        if (_initialized) IsHome = false; // choosing a project in the rail goes to its explanations
        Explanations.Refresh();
        NotifyResults();
        OnPropertyChanged(nameof(RecentTitle));
        if (!_initialized || value is null) return;

        // Remember the project and show straight away the latest thing done in it.
        var s = _settings.Current.Copy();
        s.LastViewedProject = value.IsAll ? null : value.Name;
        _settings.Save(s);
        SelectLatest();
    }

    partial void OnSelectedCategoryChanged(CategoryFilter? value) => RefreshFilters();
    partial void OnSearchTextChanged(string value) => RefreshFilters();

    public bool HasFilters => SelectedLayer?.Key is not null || SelectedCategory?.Key is not null || !string.IsNullOrWhiteSpace(SearchText);
    public bool NoResults => _store.Items.Count > 0 && Explanations.IsEmpty;
    public string EmptySummary => NoResults ? Loc.T("No explanations match the current filters.") :
        Loc.T("No explanations here yet. When an AI works on this project, they'll show up on this screen.");
    public string ResultCountText => Loc.F("Results: {0}", Explanations.Cast<Explanation>().Count());
    private int UnreadResults => Explanations.Cast<Explanation>().Count(e => !e.IsRead);
    public string MarkReadLabel => Loc.F("Mark as read ({0})", UnreadResults);
    private bool CanMarkRead() => UnreadResults > 0;

    private void RefreshFilters()
    {
        Explanations.Refresh();
        OnPropertyChanged(nameof(Recent));
        NotifyResults();
    }

    private void NotifyResults()
    {
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(NoResults));
        OnPropertyChanged(nameof(EmptySummary));
        OnPropertyChanged(nameof(ResultCountText));
        OnPropertyChanged(nameof(MarkReadLabel));
        MarkAllReadCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SelectedLayer = LayerFilters[0];
        SelectedCategory = CategoryFilters[0];
        SearchText = "";
    }

    partial void OnSelectedChanged(Explanation? value)
    {
        QuestionText = "";
        // You opened it: it interests you (once per explanation; arrowing past it doesn't count it again).
        if (value is not null && !_autoSelecting && _openedThisSession.Add(value.Id)) Attention.Opened(value);
        if (!_selectingLatest && !IsHome) MarkRead(value);
    }

    private readonly HashSet<string> _openedThisSession = [];
    private bool _selectingLatest;

    private void MarkRead(Explanation? value)
    {
        if (value is not { IsRead: false }) return;
        value.IsRead = true;
        RefreshProjects();
        _ = _store.SaveAsync();
    }

    /// <summary>A new explanation arrives (always, even when not following live). The window uses it to make the ghost react.</summary>
    public event Action<Explanation>? ExplanationArrived;

    private void OnExplanationAdded(Explanation e)
    {
        Attention.Arrived(e);
        // Of a type you almost never open: it arrives already read, not highlighted (still in the list for when you want it).
        if (Attention.IsQuiet(e)) { e.IsRead = true; RefreshProjects(); }
        bool interrupt = Attention.ShouldInterrupt(e); // only security risks, and never in focus mode
        ExplanationArrived?.Invoke(e);
        if (interrupt && SystemNotifications && Application.Current?.MainWindow is not { IsActive: true }) SystemNotifier.ShowExplanation(e);
        if (!FollowLive || Attention.Focus || Attention.IsQuiet(e) || !Filter(e)) return;
        if (SelectedProject is { IsAll: false } p && !string.Equals(p.Name, e.Project, StringComparison.OrdinalIgnoreCase)) return;
        // If you're reading another explanation, I don't take it away from you: the new one waits in the list.
        if (Selected is not null && !ReferenceEquals(Selected, _followed)) return;
        _followed = e;
        _autoSelecting = true;
        Selected = e;
        _autoSelecting = false;
    }

    private Explanation? _followed;
    private bool _autoSelecting;

    /// <summary>The AI answered a question of yours: that you were waiting for.</summary>
    private void OnExplanationUpdated(Explanation e)
    {
        RefreshProjects();
        if (!Attention.ShouldInterruptAnswer()) return;
        if (SystemNotifications && Application.Current?.MainWindow is not { IsActive: true })
            SystemNotifier.ShowNotice(Loc.F("You've got an answer · {0}", e.Project), e.Title, () => ShowExplanation(e.Id));
    }

    // ───── Focus mode and what gets highlighted ─────

    [ObservableProperty] public partial bool FocusMode { get; set; }
    [ObservableProperty] public partial string? QuietSummary { get; set; }
    /// <summary>What arrived while you were focusing (shown when the mode is turned off).</summary>
    [ObservableProperty] public partial string? FocusSummary { get; set; }

    private void RefreshAttention()
    {
        _syncingFocus = true;
        FocusMode = Attention.Focus;
        _syncingFocus = false;
        var quiet = Attention.QuietKeys();
        QuietSummary = quiet.Count == 0 ? null : Loc.T("I highlight less what you almost never open: ") + string.Join(", ", quiet.Select(Attention.LabelOf)) + ".";
    }

    private bool _syncingFocus;
    partial void OnFocusModeChanged(bool value)
    {
        if (_syncingFocus) return;
        var summary = Attention.SetFocus(value);
        FocusSummary = value ? null : summary;
    }

    [RelayCommand]
    private void ToggleFocus() => FocusMode = !FocusMode;

    [RelayCommand]
    private void HighlightAll() => Attention.HighlightAll();

    private bool Filter(object o)
    {
        if (o is not Explanation e) return false;

        if (SelectedProject is { IsAll: false } p && !string.Equals(p.Name, e.Project, StringComparison.OrdinalIgnoreCase))
            return false;

        if (SelectedCategory?.Key is { } cat && e.Category != cat)
            return false;

        if (SelectedLayer?.Key is { } layer && e.Layer != layer)
            return false;

        if (string.IsNullOrWhiteSpace(SearchText)) return true;
        var q = SearchText.Trim();
        return Contains(e.Project, q) || Contains(e.Agent, q) || Contains(e.Alternatives, q) || Contains(e.Tradeoffs, q)
            || Contains(e.Title, q) || Contains(e.Decision, q) || Contains(e.Reasoning, q) || Contains(e.Context, q)
            || Contains(e.CodeSnippet, q) || e.Files.Any(f => Contains(f, q));

        static bool Contains(string? s, string q) => s?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void RefreshProjects()
    {
        var groups = _store.Items
            .GroupBy(e => e.Project, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (Count: g.Count(), Unread: g.Count(x => !x.IsRead)), StringComparer.OrdinalIgnoreCase);

        foreach (var p in Projects.Where(p => !p.IsAll && !groups.ContainsKey(p.Name)).ToList())
        {
            if (SelectedProject == p) SelectedProject = _all;
            Projects.Remove(p);
        }

        foreach (var (name, stats) in groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var item = Projects.FirstOrDefault(p => !p.IsAll && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                item = new ProjectItem { Name = name };
                // Inserted in alphabetical order (after "All").
                int idx = 1;
                while (idx < Projects.Count && string.Compare(Projects[idx].Name, name, StringComparison.OrdinalIgnoreCase) < 0) idx++;
                Projects.Insert(idx, item);
            }
            item.Count = stats.Count;
            item.Unread = stats.Unread;
        }

        OnPropertyChanged(nameof(Recent));
        RefreshLatest();
        _all.Count = _store.Items.Count;
        NotifyResults();
        _all.Unread = UnreadCount = _store.Items.Count(e => !e.IsRead);
    }

    /// <summary>The latest explanations from all projects: in the rail, while you're on Home or in the chat.</summary>
    public ObservableCollection<Explanation> Latest { get; } = [];

    /// <summary>The same ones, grouped by project (the one with the most recent first).</summary>
    public System.ComponentModel.ICollectionView LatestView => _latestView ??= CreateLatestView();
    private System.ComponentModel.ICollectionView? _latestView;

    private System.ComponentModel.ICollectionView CreateLatestView()
    {
        var view = new System.Windows.Data.ListCollectionView(Latest);
        view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(Explanation.Project)));
        return view;
    }

    private void RefreshLatest()
    {
        // From each project, its last 3 (the project with the most recent first): that way all of them show, not just the last.
        var top = _store.Items
            .GroupBy(e => e.Project, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Max(e => e.CreatedAt))
            .Take(10)
            .SelectMany(g => g.OrderByDescending(e => e.CreatedAt).Take(3))
            .ToList();
        if (top.SequenceEqual(Latest)) return;
        Latest.Clear();
        foreach (var e in top) Latest.Add(e);
    }

    /// <summary>From the rail: to «Explanations», with that one open.</summary>
    [RelayCommand]
    private void OpenLatest(Explanation? e)
    {
        if (e is not null) ShowExplanationFromNotification(e.Id);
    }

    private bool CanAsk() => Selected is not null && !string.IsNullOrWhiteSpace(QuestionText);

    [RelayCommand(CanExecute = nameof(CanAsk))]
    private async Task AskQuestion()
    {
        await _store.AskAsync(Selected!, QuestionText.Trim());
        QuestionText = "";
    }

    private bool HasCode() => !string.IsNullOrEmpty(Selected?.CodeSnippet);

    [RelayCommand(CanExecute = nameof(HasCode))]
    private void CopyCode()
    {
        try { Clipboard.SetText(Selected!.CodeSnippet!); }
        catch (Exception ex) { Troubles.Report(Doctor.Failed(Loc.T("Couldn't copy"), ex)); }
    }

    private bool HasSelection() => Selected is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task Delete()
    {
        var e = Selected!;
        if (!BooDialog.Confirm(null, Loc.T("Delete this explanation?"), Loc.F("“{0}” will disappear from the list and from its project. This can't be undone.", e.Title),
                Loc.T("Delete"), danger: true)) return;

        Selected = null;
        await _store.DeleteAsync(e);
    }

    [RelayCommand(CanExecute = nameof(CanMarkRead))]
    private void MarkAllRead()
    {
        foreach (var e in Explanations.Cast<Explanation>().Where(e => !e.IsRead).ToList()) e.IsRead = true;
        RefreshProjects();
        _ = _store.SaveAsync();
    }

    [RelayCommand]
    private void ConnectProject() => ProjectConnectFlow.Run(_settings);

    /// <summary>Opens a folder in the editor with AI chat.</summary>
    [RelayCommand]
    private void OpenWorkspace()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("Choose the folder of the project you want to work on"),
            InitialDirectory = _settings.Current.LastProjectFolder is { } last && System.IO.Directory.Exists(last)
                ? System.IO.Path.GetDirectoryName(last) ?? last : null,
        };
        if (dialog.ShowDialog() != true) return;
        OpenWorkspaceAt(dialog.FolderName);
    }

    [RelayCommand]
    private void OpenSetup() =>
        new SetupWindow(new SetupViewModel(_settings, _store)) { Owner = Application.Current.MainWindow }.ShowDialog();

    /// <summary>Settings (Ctrl+,): appearance, editor, terminal, shortcuts and notifications. <paramref name="section"/> opens that tab.</summary>
    [RelayCommand]
    private void OpenSettings(string? section) => SettingsWindow.Open(Application.Current.MainWindow, _settings, null, section);
}
