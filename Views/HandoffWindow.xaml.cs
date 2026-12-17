using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Boo.Services;

namespace Boo.Views;

/// <summary>View and change a project's session handoff before the next session picks it up.</summary>
public partial class HandoffWindow : Window
{
    private Handoff? _current;
    private bool _loading;

    public HandoffWindow(string? project = null)
    {
        InitializeComponent();
        var all = Handoffs.LatestPerProject();
        _loading = true;
        foreach (var h in all) ProjectBox.Items.Add(h.Project);
        if (project is not null && !all.Any(h => string.Equals(h.Project, project, StringComparison.OrdinalIgnoreCase)))
            ProjectBox.Items.Insert(0, project);
        ProjectBox.SelectedItem = project is null ? ProjectBox.Items.Cast<string>().FirstOrDefault()
            : ProjectBox.Items.Cast<string>().First(p => string.Equals(p, project, StringComparison.OrdinalIgnoreCase));
        ProjectBox.Visibility = ProjectBox.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;
        Display(ProjectBox.SelectedItem as string);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    /// <summary>Opens that project's handoff (or the most recent one).</summary>
    public static void Open(Window? owner, string? project = null)
    {
        var w = new HandoffWindow(project);
        if (owner is { IsVisible: true }) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Show();
    }

    private void Project_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) Display(ProjectBox.SelectedItem as string);
    }

    private void Display(string? project)
    {
        _current = project is null ? null : Handoffs.Latest(project);
        bool has = _current is not null;
        Body.IsEnabled = SaveButton.IsEnabled = DeleteButton.IsEnabled = AgainCheck.IsEnabled = has;
        if (_current is not { } h)
        {
            StateBox.Text = PendingBox.Text = "";
            FilesText.Text = "";
            Info.Text = project is null
                ? Loc.T("There's no handoff yet. Ask the AI to save one before /clear (“save the handoff”).")
                : Loc.F("{0} has no handoff. Ask the AI to save one before /clear (“save the handoff”).", project);
            return;
        }
        StateBox.Text = h.State;
        PendingBox.Text = h.Pending;
        FilesText.Text = h.Files.Count == 0 ? "" : Loc.T("Files: ") + string.Join(", ", h.Files);
        Info.Text = Loc.F("Saved {0}on {1:MMMM d 'at' HH:mm}", (h.Agent is null ? "" : Loc.F("by {0} ", h.Agent)), h.SavedAt) +
                    (h.EditedAt is { } e ? Loc.F(" · you changed it on {0:M/d HH:mm}", e) : "") +
                    (h.UsedAt is { } u ? Loc.F(" · picked up by the {0:HH:mm} session on {1:M/d}", u, u) : Loc.T(" · no session has picked it up yet"));
        AgainCheck.IsChecked = h.UsedAt is null;
        AgainCheck.Visibility = h.UsedAt is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not { } h) return;
        Handoffs.Edit(h, StateBox.Text, PendingBox.Text, again: AgainCheck.IsChecked == true || h.UsedAt is null);
        Display(h.Project);
        Info.Text = Loc.T("Saved. ") + Info.Text;
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not { } h) return;
        if (!BooDialog.Confirm(this, Loc.T("Delete the handoff?"), Loc.F("The next session of {0} will start without it.", h.Project), Loc.T("Delete"), danger: true)) return;
        Handoffs.Delete(h);
        Display(h.Project);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Unsaved text isn't lost with Esc or Close without asking.</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_current is { } h && (StateBox.Text.Trim() != h.State || PendingBox.Text.Trim() != h.Pending))
        {
            var r = BooDialog.AskSave(this, Loc.T("Save the handoff changes?"), Loc.T("If you don't save them, the next session will start with the previous one."));
            if (r == SaveAnswer.Cancel) { e.Cancel = true; return; }
            if (r == SaveAnswer.Save) Handoffs.Edit(h, StateBox.Text, PendingBox.Text, again: AgainCheck.IsChecked == true || h.UsedAt is null);
        }
        base.OnClosing(e);
    }
}
