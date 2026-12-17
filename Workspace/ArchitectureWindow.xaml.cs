using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Boo.Ai;

namespace Boo.Workspace;

/// <summary>
/// A project's architecture diagram: Claude Code analyses it (read-only) and the diagram is drawn here
/// (Mermaid, in Windows' built-in browser) with the summary and the components beside it.
/// </summary>
public partial class ArchitectureWindow : Window
{
    private const string MermaidVersion = "11.4.1";
    private readonly WorkspaceViewModel _vm;
    private ArchitectureResult? _result;
    private CancellationTokenSource? _cts;

    private static string AssetsDir => global::Boo.Services.AppPaths.In("mermaid");

    public ArchitectureWindow(WorkspaceViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        Title = "BooSight · " + Loc.F("Architecture of {0}", vm.ProjectName);
        TitleText.Text = Loc.F("Architecture of {0}", vm.ProjectName);
        Loaded += async (_, _) =>
        {
            if (ArchitectureAnalyzer.Load(vm.Root) is { } saved) await ShowResultAsync(saved);
        };
        Closed += (_, _) =>
        {
            _cts?.Cancel();
            // The diagram's browser is released on close (not left to the collector: its finaliser can close BooSight).
            try { Web.Dispose(); } catch (Exception ex) { Services.BooLog.Error("release the diagram", ex); }
        };
    }

    private async void Analyze_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        BusyOverlay.Visibility = Visibility.Visible;
        ProgressText.Text = Loc.T("Claude Code is reading the project…");
        BusyTitle.Text = Loc.T("Analyzing the project…");
        BusyCancel.Visibility = Visibility.Visible;
        AnalyzeButton.IsEnabled = false;
        // No made-up percentage: it's unknown how many files it will read. Count what it's done and the time.
        var read = new HashSet<string>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Count() => ProgressCount.Text = (read.Count == 1 ? Loc.T("1 file read") : Loc.F("{0} files read", read.Count)) + $" · {Services.Honest.Elapsed(clock.Elapsed)}";
        var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += (_, _) => Count();
        tick.Start();
        Count();
        try
        {
            var model = _vm.IsClaudeCode ? _vm.SelectedModel?.Key : null;
            var effort = _vm.IsClaudeCode ? _vm.SelectedEffort?.Key : null;
            var extras = _vm.ExtraFolders.ToList(); // in a workspace, all its projects
            var result = await Task.Run(() => ArchitectureAnalyzer.AnalyzeAsync(_vm.Root, model, effort,
                text => Dispatcher.InvokeAsync(() =>
                {
                    ProgressText.Text = text;
                    if (text.StartsWith(Loc.F("Reading {0}…", "").TrimEnd('…'), StringComparison.Ordinal)) { read.Add(text); Count(); }
                }), _cts.Token, extras));
            await ShowResultAsync(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Services.BooLog.Error("analyse the architecture", ex);
            // Claude Code not installed or not signed in: with its fix. Anything else, in one sentence with the technical part folded.
            // After signing in, the analysis starts again by itself.
            Task Again() { Analyze_Click(this, new RoutedEventArgs()); return Task.CompletedTask; }
            Services.Troubles.Report(Services.Doctor.FromAgentError(ex.Message, Loc.T("Claude Code"), Again, () => { }, () => Task.FromResult<string?>(null))
                ?? new Services.Trouble("architecture", Loc.T("Couldn't analyze the project."), Loc.T("Retry"), _ => { Analyze_Click(this, new RoutedEventArgs()); return Task.FromResult<string?>(null); })
                   { Detail = ex.Message });
        }
        finally
        {
            tick.Stop();
            ProgressCount.Text = "";
            BusyOverlay.Visibility = Visibility.Collapsed;
            AnalyzeButton.IsEnabled = true;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void TogglePanel_Click(object sender, RoutedEventArgs e)
    {
        bool show = SidePanel.Visibility != Visibility.Visible;
        SidePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PanelButton.Content = Loc.T(show ? "Hide panel" : "Show panel");
    }

    private static string CleanLabel(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text, @"`([^`\r\n]+)`|\*\*([^*\r\n]+)\*\*", "$1$2");

    private async Task ShowResultAsync(ArchitectureResult result)
    {
        _result = result;
        UpdateGuide();
        Explore.IsEnabled = false;
        EmptyState.Visibility = Visibility.Collapsed;
        if (PanelButton.Visibility != Visibility.Visible)
        {
            SidePanel.Visibility = PanelButton.Visibility = Visibility.Visible;
            PanelButton.Content = Loc.T("Hide panel");
        }
        CopyButton.Visibility = SaveButton.Visibility = Visibility.Visible;
        AnalyzeButton.Content = Loc.T("Regenerate");
        _when = Loc.F("Generated on {0:MMM d yyyy, HH:mm} with Claude Code (read-only)", result.CreatedAt);
        WhenText.Text = _when;
        SummaryText.Text = result.Summary.Length > 0 ? CleanLabel(result.Summary) : Loc.T("(no summary)");
        _rows = result.Components.Select(c => new ComponentRow(CleanLabel(c.Name), CleanLabel(c.Description))).ToList();
        ComponentList.ItemsSource = _rows;

        try
        {
            var script = await MermaidScriptAsync(ShowDownload);
            var html = Path.Combine(AssetsDir, "diagram.html");
            await File.WriteAllTextAsync(html, Html(result, $"<script src=\"{Path.GetFileName(script)}\"></script>"));
            Web = await Services.WebViews.InitAsync(Web, () => new Microsoft.Web.WebView2.Wpf.WebView2());
            if (!_listening) { Web.CoreWebView2.WebMessageReceived += OnDiagramMessage; _listening = true; }
            Web.Visibility = Visibility.Visible;
            Web.CoreWebView2.Navigate(new Uri(html).AbsoluteUri);
        }
        catch (Exception ex)
        {
            Services.BooLog.Error("draw the architecture", ex);
            Services.Troubles.Report(ex is Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException
                ? Services.Doctor.WebView2(ex, async () => { await ShowResultAsync(result); return Web.CoreWebView2 is not null; })
                : new Services.Trouble("diagrama", Loc.T("Couldn't draw the diagram; you can copy it with “Copy Mermaid” and see it on mermaid.live."))
                  { Detail = ex.Message });
        }
    }


    /// <summary>The Mermaid library: downloaded once (from jsDelivr) and then used offline.</summary>
    private static async Task<string> MermaidScriptAsync(Action<long, long?>? progress = null)
    {
        var file = Path.Combine(AssetsDir, $"mermaid-{MermaidVersion}.min.js");
        if (File.Exists(file)) return file;
        Directory.CreateDirectory(AssetsDir);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        await Services.Honest.DownloadAsync(http, $"https://cdn.jsdelivr.net/npm/mermaid@{MermaidVersion}/dist/mermaid.min.js", file,
            progress ?? ((_, _) => { }));
        return file;
    }

    /// <summary>The first time the diagram library is downloaded: shows how much out of how much, and goes away when done.</summary>
    private void ShowDownload(long done, long? total) => Dispatcher.InvokeAsync(() =>
    {
        bool finished = total is { } t && done >= t;
        BusyOverlay.Visibility = finished ? Visibility.Collapsed : Visibility.Visible;
        BusyTitle.Text = Loc.T("Downloading the diagram library…");
        BusyCancel.Visibility = Visibility.Collapsed;
        ProgressText.Text = Loc.T("Only the first time: afterwards it works without internet.");
        BusyBar.Visibility = total is null ? Visibility.Collapsed : Visibility.Visible;
        if (total is { } all && all > 0) BusyBar.Value = 100.0 * done / all;
        ProgressCount.Text = total is { } of ? Services.Honest.Of(done, of) : Services.Honest.Size(done);
        if (finished) BusyBar.Visibility = Visibility.Collapsed;
    });

    private static readonly string PageTemplate = LoadTemplate();

    private static string LoadTemplate()
    {
        using var stream = typeof(ArchitectureWindow).Assembly.GetManifestResourceStream("BooSight.architecture.html")!;
        return new StreamReader(stream).ReadToEnd();
    }

    /// <summary>
    /// The diagram page (Assets/architecture.html), with BooSight's theme colours: each layer with its colour, the
    /// dot grid, the animated entrance and each piece's connections on hover. <paramref name="scriptTag"/>: how Mermaid is loaded.
    /// </summary>
    private string Html(ArchitectureResult r, string scriptTag, bool standalone = false)
    {
        Color C(string key, string fallback) => TryFindResource(key) switch
        {
            SolidColorBrush b => b.Color,
            Color c => c,
            _ => (Color)ColorConverter.ConvertFromString(fallback),
        };
        static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        static string Rgba(Color c, double a) => $"rgba({c.R},{c.G},{c.B},{a.ToString(System.Globalization.CultureInfo.InvariantCulture)})";
        Color bg = C("Bg", "#111317"), panel = C("Panel", "#1B1E24"), panel2 = C("Panel2", "#23272F"), text = C("Text", "#ECECEC"),
              dim = C("TextDim", "#A0A4AD"), line = C("LineStrong", "#3A3F49"), accent = C("Accent", "#F2D541"), onAccent = C("OnAccent", "#16181D");
        bool dark = (0.2126 * bg.R + 0.7152 * bg.G + 0.0722 * bg.B) / 255 < 0.5;
        Color Mix(Color a, Color b, double t) => Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

        var colors = string.Join(";", new[]
        {
            $"--bg:{Hex(bg)}", $"--panel:{Hex(panel)}", $"--node:{Hex(panel2)}", $"--text:{Hex(text)}", $"--dim:{Hex(dim)}",
            $"--line:{Hex(line)}", $"--accent:{Hex(accent)}", $"--on-accent:{Hex(onAccent)}", $"--pill:{Hex(panel)}",
            $"--edge:{Hex(Mix(bg, text, dark ? 0.38 : 0.42))}",
            $"--dot:{Rgba(text, dark ? 0.07 : 0.09)}", $"--glow:{Rgba(accent, dark ? 0.05 : 0.07)}",
            $"--shadow:{(dark ? "rgba(0,0,0,.45)" : "rgba(20,30,50,.10)")}", "--err:#ff8a8a",
            $"--hover:{Rgba(text, dark ? 0.07 : 0.06)}",
        }) + ";";
        // One colour per layer (subgraph). No yellow, which is for highlighting. Checked for colour blindness; each layer also carries its name.
        string[] palette = dark
            ? ["#65BBFF", "#FF9459", "#45D9AB", "#FF87BA", "#BC9AFF", "#51D6E8"]
            : ["#2E6FCC", "#C4501F", "#137A57", "#B83D78", "#7448C8", "#00819F"];

        static string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        var side = !standalone ? "" : $"""
            <section class="side">
              <h1>{E(TitleText.Text)}</h1>
              <p class="when">{E(WhenText.Text)}</p>
              <p>{E(CleanLabel(r.Summary))}</p>
              <h2>{E(Loc.T("Components"))}</h2>
              <ul>{string.Concat(r.Components.Select(c => $"<li><b>{E(CleanLabel(c.Name))}</b> {E(CleanLabel(c.Description))}</li>"))}</ul>
            </section>
            """;

        var values = new Dictionary<string, string>
        {
            ["{{LANG}}"] = Loc.IsEnglish ? "en" : "es",
            ["{{TITLE}}"] = E(TitleText.Text),
            ["{{COLORS}}"] = colors,
            ["{{CLASS}}"] = standalone ? "standalone" : "",
            ["{{SIDE}}"] = side,
            ["{{T_LAYERS}}"] = E(Loc.T("Layers")),
            ["{{T_HINT}}"] = E(Loc.T("Drag to move · Click a piece to see its connections")),
            ["{{T_ZOOM_OUT}}"] = E(Loc.T("Zoom out")),
            ["{{T_ZOOM_IN}}"] = E(Loc.T("Zoom in")),
            ["{{T_FIT}}"] = E(Loc.T("Fit it all")),
            ["{{COMPONENTS}}"] = JsonSerializer.Serialize(r.Components.Select(c => CleanLabel(c.Name))),
            ["{{CODE}}"] = JsonSerializer.Serialize(r.Mermaid),
            ["{{PALETTE}}"] = JsonSerializer.Serialize(palette),
            ["{{T_ERROR}}"] = JsonSerializer.Serialize(Loc.T("The diagram has a formatting error (try regenerating it):")),
        };
        var html = values.Aggregate(PageTemplate, (t, kv) => t.Replace(kv.Key, kv.Value));
        return html.Replace("{{SCRIPT}}", scriptTag); // at the end: Mermaid's script may contain anything
    }

    // ───── The components panel and the diagram, linked ─────

    private string _when = "";
    private bool _listening;
    private List<ComponentRow> _rows = [];

    /// <summary>A component in the panel: with its layer's colour in the diagram and whether it's selected there.</summary>
    public sealed class ComponentRow(string name, string description) : System.ComponentModel.INotifyPropertyChanged
    {
        public string Name { get; } = name;
        public string Description { get; } = description;
        private Brush _color = Brushes.Transparent;
        public Brush Color { get => _color; set { _color = value; Changed(nameof(Color)); } }
        private bool _selected;
        public bool IsSelected { get => _selected; set { if (_selected == value) return; _selected = value; Changed(nameof(IsSelected)); } }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string p) => PropertyChanged?.Invoke(this, new(p));
    }

    private int IndexOf(object sender) => (sender as FrameworkElement)?.DataContext is ComponentRow r ? _rows.IndexOf(r) : -1;
    private async void Component_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => await Script($"peek({IndexOf(sender)})");
    private async void Component_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => await Script("peek(-1)");
    private async void Component_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var i = IndexOf(sender);
        Select(_rows.ElementAtOrDefault(i)?.IsSelected == true ? -1 : i); // clicking the selected one releases it
        await Script($"select({(_rows.Any(r => r.IsSelected) ? i : -1)})");
    }

    private bool _exploring;

    private async void Explore_Click(object sender, RoutedEventArgs e) =>
        await Script(_exploring ? "explore(-1)" : "explore()");

    private void UpdateGuide(JsonElement? selection = null)
    {
        var name = selection?.GetProperty("name").GetString();
        _exploring = !string.IsNullOrWhiteSpace(name);
        Guide.Mood = _exploring ? Controls.GhostMood.Excited : Controls.GhostMood.Listening;
        GuideTitle.Text = _exploring ? name : Loc.T("Follow the trail");
        GuideTitle.ToolTip = GuideTitle.Text;
        Neighbours.Children.Clear();
        Explore.Content = _exploring ? Loc.T("Back to the map") : Loc.T("Where should I start?");
        if (!_exploring || selection is not { } message)
        {
            GuideNote.Text = Loc.T("I’ll take you to the piece with the most connections.");
            return;
        }
        foreach (var link in message.GetProperty("links").EnumerateArray())
        {
            int index = link.GetProperty("index").GetInt32();
            bool incoming = link.GetProperty("incoming").GetBoolean();
            string label = link.GetProperty("label").GetString() ?? "";
            var button = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("GhostButton"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 3, 0, 0),
                ToolTip = incoming ? Loc.F("Incoming from {0}", label) : Loc.F("Outgoing to {0}", label),
                Content = new System.Windows.Controls.TextBlock
                {
                    Text = (incoming ? "←  " : "→  ") + label,
                    TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13
                }
            };
            System.Windows.Automation.AutomationProperties.SetName(button, (string)button.ToolTip);
            button.Click += async (_, _) => await Script($"explore({index})");
            Neighbours.Children.Add(button);
        }
        GuideNote.Text = Neighbours.Children.Count == 0 ? Loc.T("No direct connections here.") : Loc.T("Pick a neighbour to follow the trail.");
    }

    private void Select(int index)
    {
        for (int i = 0; i < _rows.Count; i++) _rows[i].IsSelected = i == index;
    }

    /// <summary>What the diagram reports: each component's colour, how many pieces there are and which one is selected.</summary>
    private void OnDiagramMessage(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var m = doc.RootElement;
            switch (m.GetProperty("type").GetString())
            {
                case "pieces":
                    var colors = m.GetProperty("colors").EnumerateArray().ToList();
                    for (int i = 0; i < _rows.Count && i < colors.Count; i++)
                        _rows[i].Color = colors[i].GetString() is { } hex && ColorConverter.ConvertFromString(hex) is Color c
                            ? new SolidColorBrush(c) : (Brush)FindResource("TextFaint");
                    int pieces = m.GetProperty("pieces").GetInt32(), layers = m.GetProperty("layers").GetInt32(), links = m.GetProperty("links").GetInt32();
                    Explore.IsEnabled = pieces > 0;
                    WhenText.Text = Loc.F("{0} pieces in {1} layers and {2} connections. ", pieces, layers, links) + _when;
                    break;
                case "picked":
                    UpdateGuide(m);
                    var index = m.GetProperty("component").GetInt32();
                    Select(index);
                    if (index >= 0 && ComponentList.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row) row.BringIntoView();
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
    }

    private async Task Script(string js)
    {
        if (Web.CoreWebView2 is not null) await Web.CoreWebView2.ExecuteScriptAsync(js);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_result is null) return;
        try { Clipboard.SetText(_result.Mermaid); } catch (System.Runtime.InteropServices.COMException) { }
    }

    /// <summary>A standalone page (with Mermaid inside) that opens in any browser, without BooSight and offline.</summary>
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_result is null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("Save the architecture diagram"),
            FileName = $"architecture-{_vm.ProjectName}.html",
            Filter = Loc.T("HTML page (*.html)|*.html"),
            InitialDirectory = _vm.Root,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            // Inside a <script>, «</script» can't appear as is (it would close the tag too early).
            var js = (await File.ReadAllTextAsync(await MermaidScriptAsync(ShowDownload))).Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
            await File.WriteAllTextAsync(dialog.FileName, Html(_result, $"<script>{js}</script>", standalone: true), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Services.Troubles.Report(Services.Doctor.Failed(Loc.T("Couldn't save the diagram"), ex));
        }
    }
}
