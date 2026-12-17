using System.Windows;
using System.Windows.Controls;
using Boo.ViewModels;
using System.Windows.Input;

namespace Boo.Views;

/// <summary>BooSight's start screen (the main window, «Home» section).</summary>
public partial class StartPage : UserControl
{
    public StartPage() => InitializeComponent();

    public void FocusSearch()
    {
        FilterBox.Focus();
        FilterBox.SelectAll();
    }

    public bool ClearSearch()
    {
        if (FilterBox.Text.Length == 0) return false;
        FilterBox.Clear();
        FocusSearch();
        return true;
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => ClearSearch();

    private void Filter_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || DataContext is not StartViewModel vm || vm.Recent.Count == 0) return;
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            vm.OpenRecentCommand.Execute(vm.Recent[0]);
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            FocusProject(0);
        }
    }

    private void Projects_KeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Up or Key.Down) ||
            Keyboard.FocusedElement is not Button { DataContext: RecentProjectItem item }) return;
        int target = Projects.Items.IndexOf(item) + (e.Key == Key.Up ? -1 : 1);
        e.Handled = true;
        if (target < 0) FocusSearch();
        else if (target < Projects.Items.Count) FocusProject(target);
    }

    private void FocusProject(int index)
    {
        Projects.ScrollIntoView(Projects.Items[index]);
        Projects.UpdateLayout();
        if (Projects.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem row)
            row.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private void RevealRecent_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RecentProjectItem item && DataContext is StartViewModel vm)
            vm.RevealRecentCommand.Execute(item);
    }
}
