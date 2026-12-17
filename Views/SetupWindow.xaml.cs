using System.Windows;
using Boo.ViewModels;

namespace Boo.Views;

public partial class SetupWindow : Window
{
    public SetupWindow(SetupViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
