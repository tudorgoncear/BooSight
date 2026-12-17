using System.IO;
using System.Windows;
using Boo.Services;

namespace Boo.Views;

/// <summary>Create new project: name, where, template and extras (git, connect to BooSight).</summary>
public partial class NewProjectWindow : Window
{
    private readonly SettingsStore _settings;
    private CancellationTokenSource? _cts;

    /// <summary>The created folder (if created).</summary>
    public string? CreatedFolder { get; private set; }

    private bool _hasGit;

    public NewProjectWindow(SettingsStore settings)
    {
        InitializeComponent();
        _settings = settings;

        // Where: next to the last project (usually the projects folder), or Documents\Projects.
        var last = settings.Current.LastProjectFolder;
        LocationBox.Text = last is not null && Directory.Exists(last) && Path.GetDirectoryName(last) is { } parent
            ? parent
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Projects");

        // Templates needing something that isn't installed show dimmed, with the reason.
        foreach (var t in ProjectCreator.Templates)
        {
            // Own container (to be able to dim the unusable ones): the card's layout has to be given by hand,
            // otherwise WPF writes the object as is («ProjectTemplate { Key = … }»).
            // It can be chosen even if what it needs is missing: then it says what's missing and offers to install it
            // (it used to show dimmed, unclickable and without saying why).
            var item = new System.Windows.Controls.ListBoxItem { Content = t, ContentTemplate = Templates.ItemTemplate };
            _items.Add(item);
        }
        MarkMissing();
        ShowTemplates();
        Templates.SelectedIndex = 0;
        GitCheck.IsEnabled = _hasGit = Ai.ProcessRunner.FindOnPath("git") is not null;
        if (!GitCheck.IsEnabled) { GitCheck.IsChecked = false; GitCheck.ToolTip = Loc.T("git isn't installed"); }

        // Scrolled to the top on opening (selecting the first template used to scroll the view down to it).
        Loaded += (_, _) => { Scroller.ScrollToTop(); NameBox.Focus(); };
        UpdatePreview();
    }

    private ProjectTemplate? Selected => (Templates.SelectedItem as System.Windows.Controls.ListBoxItem)?.Content as ProjectTemplate;

    // ───── Template search and «See more» ─────

    /// <summary>How many show without expanding (the most used: they're first in the list).</summary>
    private const int FirstShown = 6;

    private readonly List<System.Windows.Controls.ListBoxItem> _items = [];
    private bool _expanded;

    /// <summary>
    /// Shows the right templates: when searching, all that match; otherwise, the first 6 or all with «See more».
    /// The selected one stays if still visible; otherwise the first usable one is selected.
    /// </summary>
    private void ShowTemplates()
    {
        var chosen = Templates.SelectedItem;
        var query = TemplateSearch.Text.Trim();
        var visible = query.Length > 0
            ? _items.Where(i => ((ProjectTemplate)i.Content).Matches(query)).ToList()
            : _expanded ? _items : _items.Take(FirstShown).ToList();

        Templates.Items.Clear();
        foreach (var item in visible) Templates.Items.Add(item);
        Templates.SelectedItem = chosen is not null && visible.Contains(chosen) ? chosen : visible.FirstOrDefault(i => i.IsEnabled);

        NoTemplates.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int hidden = _items.Count - FirstShown;
        MoreTemplates.Visibility = query.Length == 0 && hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        MoreTemplates.Content = _expanded ? Loc.T("Show less") : Loc.F("Show more ({0})", hidden);
    }

    private void TemplateSearch_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ShowTemplates();

    private void MoreTemplates_Click(object sender, RoutedEventArgs e)
    {
        _expanded = !_expanded;
        ShowTemplates();
    }

    private void Fields_Changed(object sender, RoutedEventArgs e)
    {
        UpdatePreview();
        UpdateMissing();
    }

    /// <summary>Templates whose program isn't installed: marked («Needs Rust»), with Tag = «falta».</summary>
    private void MarkMissing()
    {
        foreach (var item in _items)
            item.Tag = item.Content is ProjectTemplate t && !ProjectCreator.IsAvailable(t) ? "falta" : null;
    }

    /// <summary>A chosen one needs something missing: what's missing, «Install it» and «Create project» disabled until it's there.</summary>
    private void UpdateMissing()
    {
        if (InstallButton is null) return;
        bool missing = (Templates.SelectedItem as System.Windows.Controls.ListBoxItem)?.Tag as string == "falta" && Selected is { } t;
        // Only what's needed to generate the project blocks «Create»; what's only needed to run it is said, not imposed.
        CreateButton.IsEnabled = !(missing && Selected!.NeededToCreate) && _cts is null;
        InstallButton.Visibility = missing && Selected?.InstallId is not null ? Visibility.Visible : Visibility.Collapsed;
        if (missing)
        {
            InstallButton.Content = Loc.F("Install {0}", Selected!.RequiresName);
            Status.Text = !Selected.NeededToCreate
                ? Loc.F("To run it you need {0}, which isn't installed. You can create the project now and install it later.", Selected.RequiresName)
                : Selected.InstallId is null
                ? Loc.F("This template needs {0}, which isn't installed on this computer.", Selected.RequiresName)
                : Loc.F("This template needs {0}, which isn't installed. I'll install it and you can use it without leaving here.", Selected.RequiresName);
            Status.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Text");
        }
        else if (_cts is null && Status.Text.StartsWith(Loc.T("This template needs"))) Status.Text = "";
    }

#if DEBUG
    internal void DevPick(string name)
    {
        var item = _items.FirstOrDefault(i => i.Content is ProjectTemplate t && t.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;
        _expanded = true;
        ShowTemplates();
        Templates.SelectedItem = item;
        Templates.ScrollIntoView(item);
    }
#endif

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { InstallId: { } id } t) return;
        InstallButton.IsEnabled = false;
        Status.Text = Loc.F("Installing {0} in another window… Come back here when it's done.", t.RequiresName);
        try
        {
            await Ai.AgentInstaller.RunInTerminalAsync(Loc.F("Install {0}", t.RequiresName),
                $"winget install -e --id {id} --accept-source-agreements --accept-package-agreements");
        }
        catch (Exception ex) { Services.BooLog.Error("install for the template", ex); }
        finally { InstallButton.IsEnabled = true; }
        MarkMissing();
        Status.Text = ProjectCreator.IsAvailable(t)
            ? Loc.F("{0} is installed: you can create the project now.", t.RequiresName)
            : Loc.F("{0} doesn't show up yet. If the installation finished fine, close and reopen this window.", t.RequiresName);
        UpdateMissing();
    }

    private void UpdatePreview()
    {
        if (PathPreview is null) return;
        var name = NameBox.Text.Trim();
        var error = name.Length == 0 ? null : ProjectCreator.ValidateName(NameBox.Text);
        PathPreview.Text = error ?? (name.Length == 0 ? "" : Loc.F("It will be created in {0}", Path.Combine(LocationBox.Text.Trim(), name)));
        PathPreview.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, error is null ? "TextDim" : "Err");
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("Where is the project created?"),
            InitialDirectory = Directory.Exists(LocationBox.Text) ? LocationBox.Text : null,
        };
        if (dialog.ShowDialog(this) == true) LocationBox.Text = dialog.FolderName;
    }

    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text;
        if (ProjectCreator.ValidateName(name) is { } error) { Status.Text = error; NameBox.Focus(); return; }
        if (Selected is not { } template) { Status.Text = Loc.T("Choose a template."); return; }
        if (template.NeededToCreate && !ProjectCreator.IsAvailable(template)) { UpdateMissing(); return; }
        var location = LocationBox.Text.Trim();
        if (location.Length == 0) { Status.Text = Loc.T("Choose where it's created."); return; }

        SetBusy(true);
        _cts = new CancellationTokenSource();
        try
        {
            CreatedFolder = await ProjectCreator.CreateAsync(template, name.Trim(), location, GitCheck.IsChecked == true,
                BooCheck.IsChecked == true, _settings.Current,
                line => Dispatcher.InvokeAsync(() => { if (line.Trim().Length > 0) Status.Text = line.Trim(); }),
                _cts.Token);
            // It's created: drop the cancellation before closing (otherwise OnClosing thinks it's still creating, cancels the close
            // and the window stays open without opening the project).
            _cts.Dispose();
            _cts = null;
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            Status.Text = Loc.T("Cancelled.");
        }
        catch (Exception ex)
        {
            // In one sentence; the technical part on hover (and in the log).
            Services.BooLog.Error("create the project", ex);
            Status.Text = Loc.F("Couldn't create the project: {0}.", Services.Doctor.Why(ex));
            Status.ToolTip = Services.Doctor.Technical(ex);
        }
        finally
        {
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
        }
    }

#if DEBUG
    /// <summary>Creates an «Empty folder» project with that name in that folder, as if «Create project» were clicked.</summary>
    internal void DevCreate(string name, string location, string template = "empty")
    {
        NameBox.Text = name;
        LocationBox.Text = location;
        if (_items.FirstOrDefault(i => i.Content is ProjectTemplate t && t.Key == template) is { } item)
        {
            _expanded = true;
            ShowTemplates();
            Templates.SelectedItem = item;
        }
        CreateButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }
#endif

    private void SetBusy(bool busy)
    {
        CreationLoader.IsBusy = busy;
        CreateButton.IsEnabled = !busy;
        NameBox.IsEnabled = LocationBox.IsEnabled = Templates.IsEnabled = BooCheck.IsEnabled = !busy;
        GitCheck.IsEnabled = !busy && _hasGit; // without git installed it stays disabled
        CreateButton.Content = busy ? Loc.T("Creating…") : Loc.T("Create project");
    }

    /// <summary>The ✕ while creating: stop first (npm install, dotnet new…), as with Cancel.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_cts is not null) { _cts.Cancel(); e.Cancel = true; return; }
        base.OnClosing(e);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) { _cts.Cancel(); return; } // creating: stop first
        DialogResult = false;
    }
}
