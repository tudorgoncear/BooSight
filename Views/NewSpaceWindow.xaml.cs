using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using Boo.Services;
using Boo.Workspace;

namespace Boo.Views;

/// <summary>Create a workspace: which projects go in (with suggestions from neighbouring folders), its name and where.</summary>
public partial class NewSpaceWindow : Window
{
    private readonly SettingsStore _settings;
    private readonly ObservableCollection<string> _folders = [];
    private readonly ObservableCollection<string> _suggestions = [];
    private bool _nameTouched;
    private bool _settingName;

    /// <summary>The folder of the created workspace (if created).</summary>
    public string? CreatedFolder { get; private set; }

    /// <param name="folders">The projects the list starts with.</param>
    /// <param name="intro">Notice at the top (e.g. when merging the open project with another: that a new workspace is created).</param>
    public NewSpaceWindow(SettingsStore settings, IEnumerable<string>? folders = null, string? intro = null)
    {
        InitializeComponent();
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        _settings = settings;
        foreach (var f in folders ?? []) AddFolder(f);
        FolderList.ItemsSource = _folders;
        SuggestList.ItemsSource = _suggestions;
        if (intro is not null) { IntroText.Text = intro; IntroBox.Visibility = Visibility.Visible; }

        LocationBox.Text = _folders.Count > 0 && Path.GetDirectoryName(_folders[0]) is { } parent ? parent
            : settings.Current.LastProjectFolder is { } last && Path.GetDirectoryName(last) is { } p2 ? p2
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Projects");
        Refresh();
        Loaded += (_, _) =>
        {
            if (_folders.Count < 2) AddButton.Focus();
            else NameBox.Focus();
        };
    }

    private void AddFolder(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (_folders.Any(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase))) return;
        _folders.Add(folder);
    }

    /// <summary>Suggestions, default name (as long as you haven't changed it) and the path to be created.</summary>
    private void Refresh()
    {
        ProjectHint.Text = _folders.Count switch
        {
            0 => Loc.T("Select at least two folders. You can select several at once."),
            1 => Loc.T("Add at least one more project."),
            _ => Loc.F("{0} projects selected", _folders.Count)
        };
        _suggestions.Clear();
        foreach (var s in ProjectSpace.Suggestions(_folders)) _suggestions.Add(s);
        SuggestBox.Visibility = _suggestions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_nameTouched)
        {
            _settingName = true;
            NameBox.Text = _folders.Count > 0 ? ProjectSpace.DefaultName(_folders) : "";
            _settingName = false;
        }
        UpdatePreview();
    }

    private int _previewVersion;
    private async void UpdatePreview()
    {
        var version = ++_previewVersion;
        Status.Text = PathPreview.Text = "";
        Status.ToolTip = null;
        CreateButton.IsEnabled = false;
        var name = NameBox.Text;
        var location = LocationBox.Text.Trim();
        var error = ProjectCreator.ValidateName(name);
        if (error == null && name.EndsWith('.')) error = Loc.T("The name cannot end with a dot.");
        if (error != null)
        {
            if (name.Length > 0 || _folders.Count >= 2) ShowPreview(error, name.Length > 0);
            return;
        }
        var target = Path.Combine(location, name);
        ShowPreview(Loc.F("Space folder: {0}", target), false);
        await Task.Delay(180);
        if (version != _previewVersion) return;
        var issue = await Task.Run(() =>
        {
            if (!Path.IsPathFullyQualified(location) || !Directory.Exists(location)) return 1;
            try
            {
                if (File.Exists(target) || (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())) return 2;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 3; }
            return 0;
        });
        if (version != _previewVersion) return;
        if (issue == 1) ShowPreview(Loc.T("Choose an existing folder with a full path."), true);
        else if (issue == 2) ShowPreview(Loc.T("This name is already in use here. Choose another name."), true);
        else if (issue == 3) ShowPreview(Loc.T("Cannot access the destination folder."), true);
        else CreateButton.IsEnabled = _folders.Count >= 2;
    }

    private void ShowPreview(string text, bool error)
    {
        PathPreview.Text = text;
        PathPreview.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, error ? "Err" : "TextDim");
    }

    private void Fields_Changed(object sender, RoutedEventArgs e)
    {
        if (PathPreview is null) return;
        if (sender == NameBox && !_settingName) _nameTouched = true;
        UpdatePreview();
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("Add project to the space"),
            InitialDirectory = Directory.Exists(LocationBox.Text) ? LocationBox.Text : null,
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        foreach (var f in dialog.FolderNames) AddFolder(f);
        Refresh();
    }

    private void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is string f) { _folders.Remove(f); Refresh(); }
    }

    private void Suggestion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is string f) { AddFolder(f); Refresh(); }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("Where is the space created?"),
            InitialDirectory = Directory.Exists(LocationBox.Text) ? LocationBox.Text : null,
        };
        if (dialog.ShowDialog(this) == true) LocationBox.Text = dialog.FolderName;
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        Status.Text = "";
        if (_folders.Count < 2) { Status.Text = Loc.T("A space brings together at least two projects."); return; }
        var name = NameBox.Text;
        if (ProjectCreator.ValidateName(name) is { } error) { Status.Text = error; NameBox.Focus(); return; }
        var location = LocationBox.Text.Trim();
        if (!Directory.Exists(location)) { Status.Text = Loc.T("The “Where” folder doesn't exist."); return; }
        try
        {
            CreatedFolder = ProjectSpace.Create(name.Trim(), location, _folders.ToList(), _settings.Current);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Services.BooLog.Error("crear el espacio", ex);
            Status.Text = Loc.F("Couldn't create the space: {0}.", Services.Doctor.Why(ex));
            Status.ToolTip = Services.Doctor.Technical(ex);
        }
    }
}
