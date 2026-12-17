using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Boo.Services;

namespace Boo.ViewModels;

/// <summary>An «Open recent» project: name, path and when it was used.</summary>
public sealed record RecentProjectItem(string Name, string Path, string Folder, string When, bool IsBooConnected, bool IsSpace = false)
{
    /// <summary>What it is (C#, TypeScript…), for its icon; null while checking or if unknown.</summary>
    public Services.ProjectKind? Kind { get; init; }
    public bool HasKind => Kind is not null && !IsMulti;
    /// <summary>A folder with several projects inside (different languages): which ones, for its label.</summary>
    public IReadOnlyList<Services.ProjectKind> Parts { get; init; } = [];
    public bool IsMulti => Parts.Count > 1;
    public string PartsText => IsMulti
        ? Services.Loc.F("{0} projects", Parts.Count) + " · " + string.Join(", ", Parts.Select(p => p.Name).Distinct().Take(4)) + (Parts.Select(p => p.Name).Distinct().Count() > 4 ? "…" : "")
        : "";
    public bool ShowFolderIcon => !HasKind && !IsMulti;
    public System.Windows.Media.Brush? KindBrush => Themes.ThemeManager.TintBrush(Kind?.Tint);
    public string? Framework => Kind?.Framework;
    public bool HasFramework => !IsMulti && !string.IsNullOrEmpty(Kind?.Framework);
    /// <summary>The folder it's in, with «~» instead of C:\Users\your-user (reads much better).</summary>
    public string ShortFolder
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Folder.StartsWith(home, StringComparison.OrdinalIgnoreCase) ? "~" + Folder[home.Length..] : Folder;
        }
    }
}

/// <summary>
/// The start screen (like Visual Studio's): open a recent project, create a new one,
/// open a folder or connect a project, and BooSight's and Claude Code's release notes.
/// </summary>
public sealed partial class StartViewModel : ObservableObject
{
    private readonly SettingsStore _settings;
    private readonly Action<string> _openProject;
    private readonly Action _connectProject;
    private List<RecentProjectItem> _all = [];

    public StartViewModel(SettingsStore settings, Action<string> openProject, Action connectProject)
    {
        _settings = settings;
        _openProject = openProject;
        _connectProject = connectProject;
        Filter = "";
        RefreshRecent();
        LoadNews();
    }

    public ObservableCollection<RecentProjectItem> Recent { get; } = [];
    /// <summary>BooSight's version history, newest first.</summary>
    public ObservableCollection<ReleaseNote> News { get; } = [];

    /// <summary>«Early Preview · v0.1.0».</summary>
    public string VersionText => NewsFeed.Label;

    /// <summary>Filters «Open recent» by name or path.</summary>
    [ObservableProperty] public partial string Filter { get; set; }

    [ObservableProperty] public partial bool HasRecent { get; set; }

    [ObservableProperty] public partial bool NoMatches { get; set; }

    public string Greeting => DateTime.Now.Hour switch
    {
        < 6 => Loc.T("Good evening"),
        < 14 => Loc.T("Good morning"),
        < 21 => Loc.T("Good afternoon"),
        _ => Loc.T("Good evening"),
    };

    partial void OnFilterChanged(string value) => ApplyFilter();

    /// <summary>Rereads the recent projects (when coming back to the start screen).</summary>
    public void RefreshRecent()
    {
        var list = Workspace.WorkspaceSessionStore.Recent().ToList();
        // The last one chosen when connecting or opening, even if it was never opened in the editor.
        if (_settings.Current.LastProjectFolder is { } last && Directory.Exists(last) &&
            !list.Any(r => string.Equals(Norm(r.Root), Norm(last), StringComparison.OrdinalIgnoreCase)))
            list.Add((last, Directory.GetLastWriteTime(last)));

        _all = list
            .GroupBy(r => Norm(r.Root), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(r => r.LastUsed).First())
            .OrderByDescending(r => r.LastUsed)
            .Select(r => new RecentProjectItem(
                new DirectoryInfo(r.Root).Name,
                r.Root,
                Path.GetDirectoryName(Norm(r.Root)) ?? "",
                Ago(r.LastUsed),
                Services.ProjectConnector.IsConnected(r.Root),
                Workspace.ProjectSpace.IsSpace(r.Root)))
            .ToList();
        ApplyFilter();
        OnPropertyChanged(nameof(Greeting));
        _ = DetectKindsAsync(_all);
    }

    /// <summary>
    /// Each recent project's language, for its icon (like in the tree: «C#», «TS», «Py»…). If the folder groups several
    /// projects, the one that repeats most in its subfolders. Off the UI thread: it may touch the disk.
    /// </summary>
    private async Task DetectKindsAsync(List<RecentProjectItem> items)
    {
        var kinds = await Task.Run(() => items.Select(i => (i.Path, Info: KindOf(i.Path))).ToList());
        if (!ReferenceEquals(items, _all)) return; // the list has already been reread
        var byPath = kinds.ToDictionary(k => k.Path, k => k.Info, StringComparer.OrdinalIgnoreCase);
        _all = [.. _all.Select(r => byPath.TryGetValue(r.Path, out var k) ? r with { Kind = k.Kind, Parts = k.Parts } : r)];
        ApplyFilter();
    }

    /// <summary>
    /// What the folder is: a project (its language), or a folder with several projects inside. If all the ones inside are
    /// the same language, it counts as that; if they're several, it's «several» and it says which.
    /// </summary>
    private static (ProjectKind? Kind, List<ProjectKind> Parts) KindOf(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return (null, []);
            if (ProjectKinds.Detect(dir) is { } own) return (own, []);
            var parts = Directory.EnumerateDirectories(dir).Take(60)
                .Where(d => !System.IO.Path.GetFileName(d).StartsWith('.') && System.IO.Path.GetFileName(d) is not ("node_modules" or "bin" or "obj"))
                .Select(ProjectKinds.Detect).OfType<ProjectKind>().ToList();
            if (parts.Count == 0) return (null, []);
            if (parts.Select(p => p.Abbr).Distinct().Count() == 1) return (parts[0] with { Framework = null }, parts.Count > 1 ? parts : []);
            return (parts.GroupBy(k => k.Abbr).OrderByDescending(g => g.Count()).First().First(), parts);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return (null, []); }
    }

    private void ApplyFilter()
    {
        var q = Filter.Trim();
        Recent.Clear();
        foreach (var r in _all.Where(r => q.Length == 0 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                       || r.Path.Contains(q, StringComparison.OrdinalIgnoreCase)
                                                       || r.Kind?.Abbr.Contains(q, StringComparison.OrdinalIgnoreCase) == true
                                                       || r.Kind?.Name.Contains(q, StringComparison.OrdinalIgnoreCase) == true
                                                       || r.Framework?.Contains(q, StringComparison.OrdinalIgnoreCase) == true
                                                       || r.Parts.Any(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))))
            Recent.Add(r);
        HasRecent = _all.Count > 0;
        NoMatches = HasRecent && q.Length > 0 && Recent.Count == 0;
    }

    /// <summary>Is it connected to BooSight? (its .mcp.json names us). A locked file or one without permission counts as «no»:
    /// an exception here used to stop BooSight from starting.</summary>
    /// <summary>The versions, with «New» on the ones you hadn't seen; from now on they count as seen.</summary>
    private void LoadNews()
    {
        foreach (var n in NewsFeed.WithNew(_settings.Current.LastSeenVersion)) News.Add(n);
        var s = _settings.Current;
        if (s.LastSeenVersion != NewsFeed.Current.ToString())
        {
            s.LastSeenVersion = NewsFeed.Current.ToString();
            _settings.Save(s);
        }
    }

    private static string Norm(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

    private static string Ago(DateTime when)
    {
        var span = DateTime.Now - when;
        if (span.TotalMinutes < 1) return Loc.T("just now");
        if (span.TotalHours < 1) return Loc.F("{0} min ago", (int)span.TotalMinutes);
        if (when.Date == DateTime.Today) return Loc.F("today, {0:HH:mm}", when);
        if (when.Date == DateTime.Today.AddDays(-1)) return Loc.F("yesterday, {0:HH:mm}", when);
        if (span.TotalDays < 7) return Loc.F("{0} days ago", (DateTime.Today - when.Date).Days); // by date: «the day before yesterday» is 2, not 1
        return when.ToString(Loc.T("MMM d, yyyy"), Loc.Culture);
    }

    [RelayCommand]
    private void OpenRecent(RecentProjectItem? item)
    {
        if (item is null) return;
        if (!Directory.Exists(item.Path))
        {
            Views.BooDialog.Info(null, Loc.T("That folder is gone"), Loc.F("I can't find {0}. It may have been moved or deleted, or be on a disconnected drive.", item.Path),
                tone: Views.DialogTone.Warning);
            return;
        }
        _openProject(item.Path);
    }

    [RelayCommand]
    private void RevealRecent(RecentProjectItem? item)
    {
        if (item is null || !Directory.Exists(item.Path)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{item.Path}\"") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("Open a project folder"),
            InitialDirectory = _settings.Current.LastProjectFolder is { } last && Directory.Exists(last) ? Path.GetDirectoryName(last) : null,
        };
        if (dialog.ShowDialog() == true) _openProject(dialog.FolderName);
    }

    [RelayCommand]
    private void NewProject()
    {
        var window = new Views.NewProjectWindow(_settings) { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() == true && window.CreatedFolder is { } folder)
        {
            _openProject(folder);
            RefreshRecent();
        }
    }

    [RelayCommand]
    private void NewSpace()
    {
        var window = new Views.NewSpaceWindow(_settings) { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() == true && window.CreatedFolder is { } folder)
        {
            _openProject(folder);
            RefreshRecent();
        }
    }

    [RelayCommand]
    private void ConnectProject() => _connectProject();

    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
