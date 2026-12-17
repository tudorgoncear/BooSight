using System.ComponentModel;
using System.Windows;
using Boo.Themes;

namespace Boo.Views;

/// <summary>
/// Shown the first time (or while no theme is saved), before the main window.
/// Closing it also counts as a choice: the current theme is saved.
/// </summary>
public partial class ThemePickerWindow : Window
{
    public ThemePickerWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => Chooser.FocusSelected();
    }

    private void Start_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        ThemeManager.Persist();
        base.OnClosing(e);
    }
}
