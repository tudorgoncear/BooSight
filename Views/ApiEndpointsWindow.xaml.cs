using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Boo.Services;

namespace Boo.Views;

/// <summary>Add and edit OpenAI-compatible APIs. Works on a copy and only saves when Save is clicked.</summary>
public partial class ApiEndpointsWindow : Window
{
    private sealed class Row
    {
        public string Name { get; set; } = "";
        public string BaseUrl { get; set; } = "";
        public string Model { get; set; } = "";
        public string? KeyProtected { get; set; }
        public string? NewKey { get; set; }
    }

    private static readonly (string Name, string Url, string KeyHint)[] Known =
    [
        ("OpenAI", "https://api.openai.com/v1", Loc.T("platform.openai.com → API keys")),
        ("OpenRouter", "https://openrouter.ai/api/v1", Loc.T("openrouter.ai → Keys. Gives access to many models with a single key.")),
        ("DeepSeek", "https://api.deepseek.com/v1", Loc.T("platform.deepseek.com → API keys")),
        (Loc.T("Groq"), "https://api.groq.com/openai/v1", Loc.T("console.groq.com → API keys")),
        (Loc.T("LM Studio"), "http://localhost:1234/v1", Loc.T("Local model in LM Studio: no key needed.")),
        (Loc.T("Other@@f"), "https://", Loc.T("The one your provider gives you (if it asks for one).")),
    ];

    private readonly SettingsStore _settings;
    private readonly ObservableCollection<Row> _rows;
    private bool _loading;

    public ApiEndpointsWindow(SettingsStore settings)
    {
        InitializeComponent();
        _settings = settings;
        _rows = new(settings.Current.ApiEndpoints.Select(e => new Row
        {
            Name = e.Name, BaseUrl = e.BaseUrl, Model = e.Model, KeyProtected = e.ApiKeyProtected,
        }));
        List.ItemsSource = _rows;

        foreach (var k in Known)
        {
            // Normal secondary button (not ghost): they're actions, not labels.
            var b = new Button { Content = k.Name, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 6) };
            b.Click += (_, _) =>
            {
                var row = new Row { Name = k.Name, BaseUrl = k.Url };
                _rows.Add(row);
                List.SelectedItem = row;
                var target = k.Url == "https://" ? NameBox : ModelBox; // «Other»: no address of its own
                Dispatcher.BeginInvoke(() => target.Focus(), System.Windows.Threading.DispatcherPriority.Input);
            };
            Presets.Children.Add(b);
        }

        if (_rows.Count > 0) List.SelectedIndex = 0;
    }

    private Row? Current => List.SelectedItem as Row;

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _loading = true;
        var r = Current;
        Form.IsEnabled = r is not null;
        Form.Visibility = r is null ? Visibility.Collapsed : Visibility.Visible;
        FormEmpty.Visibility = r is null ? Visibility.Visible : Visibility.Collapsed;
        FormEmptyTitle.Text = _rows.Count == 0 ? Loc.T("You don't have any API yet") : Loc.T("Choose an API from the list");
        NameBox.Text = r?.Name ?? "";
        UrlBox.Text = r?.BaseUrl ?? "";
        ModelBox.Text = r?.Model ?? "";
        KeyBox.Password = "";
        KeyHint.Text = r is null ? "" :
            r.KeyProtected is not null ? Loc.T("There's a key saved. Type another one to change it.")
            : Known.FirstOrDefault(k => k.Name == r.Name).KeyHint ?? "";
        _loading = false;
    }

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || Current is not { } r) return;
        r.Name = NameBox.Text.Trim();
        r.BaseUrl = UrlBox.Text.Trim();
        r.Model = ModelBox.Text.Trim();
        List.Items.Refresh();
    }

    private void KeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_loading && Current is { } r) r.NewKey = KeyBox.Password;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } r) _rows.Remove(r);
        if (_rows.Count > 0) List.SelectedIndex = 0;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var bad = _rows.FirstOrDefault(r => !Uri.TryCreate(r.BaseUrl, UriKind.Absolute, out _) || r.Model.Length == 0 || r.Name.Length == 0);
        if (bad is not null)
        {
            List.SelectedItem = bad;
            Status.Text = Loc.T("This API is missing its name, URL or model. Fill it in and save again.");
            Status.SetResourceReference(TextBlock.ForegroundProperty, "Err"); // follows the theme live
            return;
        }

        var endpoints = _rows.Select(r =>
        {
            var ep = new ApiEndpoint { Name = r.Name, BaseUrl = r.BaseUrl, Model = r.Model, ApiKeyProtected = r.KeyProtected };
            if (!string.IsNullOrEmpty(r.NewKey)) ep.ApiKey = r.NewKey;
            return ep;
        }).ToList();

        var s = _settings.Current.Copy();
        s.ApiEndpoints = endpoints;
        _settings.Save(s);
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
