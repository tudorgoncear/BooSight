using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Boo.Models;
using Boo.Services;
using Boo.ViewModels;

namespace Boo.Views;

public partial class GlossaryPage : UserControl
{
    private sealed record Row(Concept Term)
    {
        public string Name => Term.Name;
        public bool Known => Term.Known;
        public string Summary => Term.SeenIn.Count == 1 ? Loc.T("1 explanation") : Loc.F("{0} explanations", Term.SeenIn.Count);
        public string SearchText { get; } = Normalize($"{Term.Name} {Term.Definition} {string.Join(" ", Term.Projects)}");
    }

    private MainViewModel? _main;
    private List<Row> _rows = [];
    private Concept? Current => (Terms.SelectedItem as Row)?.Term;

    public GlossaryPage()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => Attach();
        DataContextChanged += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
        Loaded += (_, _) => Attach();
    }

    private void Detach()
    {
        if (_main == null) return;
        Glossary.Changed -= Refresh;
        _main.Store.Items.CollectionChanged -= StoreChanged;
        _main = null;
    }

    private void Attach()
    {
        Detach();
        if (!IsVisible || DataContext is not MainViewModel main) return;
        _main = main;
        Glossary.Changed += Refresh;
        main.Store.Items.CollectionChanged += StoreChanged;
        Learn.IsChecked = main.Settings.Current.LearningMode;
        Rebuild();
    }

    private void StoreChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();
    private void Refresh() => Dispatcher.InvokeAsync(Rebuild);

    private void Rebuild()
    {
        if (_main == null) return;
        _rows = Glossary.Build(_main.Store.Items).OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new Row(c)).ToList();
        var known = _rows.Count(r => r.Known);
        Counts.Text = _rows.Count == 0 ? Loc.T("Concepts from your projects") :
            Loc.F("Learning · {0}", _rows.Count - known) + "     " + Loc.F("Known · {0}", known);
        ApplyFilter();
    }

    private static string Normalize(string text) => Categories.RemoveAccents(text.Trim().ToLowerInvariant());

    private void ApplyFilter()
    {
        if (_main == null) return;
        var key = Current?.Key;
        var index = Terms.SelectedIndex;
        var query = Normalize(Query.Text);
        var matches = _rows.Where(r => (All.IsChecked == true || r.Known == (Known.IsChecked == true))
            && r.SearchText.Contains(query)).ToList();
        Terms.ItemsSource = matches;
        if (matches.Count > 0)
        {
            Terms.SelectedItem = matches.FirstOrDefault(r => r.Term.Key == key) ?? matches[Math.Clamp(index, 0, matches.Count - 1)];
            Terms.ScrollIntoView(Terms.SelectedItem);
        }
        Empty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Reader.Visibility = matches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Reset.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Message.Text = _rows.Count == 0
            ? Loc.T("No concepts yet. When an AI explains a decision to you, BooSight will recognize the concepts it uses (Repository, async/await, cache, indexes…) and save them here.")
            : Loc.T("No concept matches.");
    }

    private void Term_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Current is not { } c) return;
        Heading.Text = c.Name;
        Date.Text = Loc.F("First seen on {0:d MMM yyyy}", c.FirstSeen.LocalDateTime);
        Definition.Text = string.IsNullOrWhiteSpace(c.Definition) ? Loc.T("No definition yet. See the related explanations.") : c.Definition;
        Toggle.Content = c.Known ? Loc.T("Learn it again") : Loc.T("I know it");
        Toggle.Style = (Style)FindResource(c.Known ? "GhostButton" : "AccentButton");
        Hint.Visibility = c.LooksKnown ? Visibility.Visible : Visibility.Collapsed;
        Links.ItemsSource = Enumerable.Reverse(c.SeenIn).Select(item => new
        {
            Item = item,
            item.Title,
            Metadata = $"{item.Project} · {item.CreatedAt.LocalDateTime:d MMM yyyy}"
        });
        Reader.ScrollToTop();
    }

    private void Learning_Click(object sender, RoutedEventArgs e)
    {
        if (_main == null) return;
        var settings = _main.Settings.Current;
        settings.LearningMode = Learn.IsChecked == true;
        _main.Settings.Save(settings);
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } term) Glossary.SetKnown(term.Key, !term.Known);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Explanation item }) _main?.ShowExplanation(item.Id);
    }

    public void FocusSearch() { Query.Focus(); Query.SelectAll(); }
    private void Search_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();
    private void Clear_Click(object sender, RoutedEventArgs e) { Query.Clear(); FocusSearch(); }
    private void Reset_Click(object sender, RoutedEventArgs e) { All.IsChecked = true; Clear_Click(sender, e); }
    private void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Query.Text.Length > 0) { Query.Clear(); e.Handled = true; }
    }
}
