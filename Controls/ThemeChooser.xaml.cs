using System.Windows;
using System.Windows.Controls;
using Boo.Themes;

namespace Boo.Controls;

public sealed record ThemeOption(string Key, string Name, string Description);

/// <summary>
/// The three themes as cards with a thumbnail. Choosing one applies it instantly and saves it.
/// Keyboard friendly (arrows to move; the theme follows the selection).
/// </summary>
public partial class ThemeChooser : UserControl
{
    public static readonly IReadOnlyList<ThemeOption> All =
    [
        new(ThemeManager.Tradicional, Loc.T("Classic"), Loc.T("BooSight's blue night, the original.")),
        new(ThemeManager.Oscuro, Loc.T("Dark"), Loc.T("Neutral greys, no tint. Like many IDEs.")),
        new(ThemeManager.Claro, Loc.T("Light"), Loc.T("Warm paper and ink, for working by day.")),
    ];

    public ThemeChooser()
    {
        InitializeComponent();
        Options.ItemsSource = All;
        Options.SelectedItem = All.First(o => o.Key == ThemeManager.Current);
    }

    /// <summary>Puts keyboard focus on the chosen card.</summary>
    public void FocusSelected()
    {
        Options.UpdateLayout();
        if (Options.ItemContainerGenerator.ContainerFromItem(Options.SelectedItem) is ListBoxItem item) item.Focus();
    }

    private void Options_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Options.SelectedItem is ThemeOption o && IsLoaded) ThemeManager.Choose(o.Key);
    }
}
