using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Boo.Ai;

namespace Boo.Views;

/// <summary>
/// The local models store: looks at the PC, recommends three (room to spare, balanced, at the limit) and installs them with Ollama.
/// Where they're downloaded is shown below and changed with one click; there's never a dialog asking.
/// </summary>
public partial class ModelStoreWindow : Window
{
    private readonly Func<string, Task> _installed;  // reload the AI list
    private readonly Action<string> _use;            // pick that model in the chat
    private PcInfo _pc = new(null, 0, 8, Environment.ProcessorCount);
    private IReadOnlyList<LocalModel> _catalog = [];
    private HashSet<string> _have = [];
    private readonly Dictionary<string, CancellationTokenSource> _downloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(Button Button, ProgressBar Bar, TextBlock Status, Controls.BooLoader Loader)>> _actions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<TextBlock>> _modelLabels = new(StringComparer.OrdinalIgnoreCase);
    private bool _moving;
    private (LocalModel? Light, LocalModel? Balanced, LocalModel? Max) _picks;

    public ModelStoreWindow(Func<string, Task> installed, Action<string> use)
    {
        _installed = installed;
        _use = use;
        InitializeComponent();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closing += (_, e) =>
        {
            if (_downloads.Values.Any(cts => !cts.IsCancellationRequested) &&
                !BooDialog.Confirm(this, Loc.T("Close the model store?"),
                    Loc.T("Downloads in progress will be canceled. Installed models will stay on this computer."),
                    Loc.T("Cancel downloads"), Loc.T("Keep downloading"), danger: true, width: 510))
                e.Cancel = true;
        };
        Closed += (_, _) => { foreach (var c in _downloads.Values.ToArray()) c.Cancel(); };
        Loaded += async (_, _) =>
        {
            CatalogLoader.IsBusy = true;
            ShowSkeletons();
            try { await LoadAsync(); }
            catch (Exception ex) { Picks.Children.Clear(); PcText.Text = Services.Doctor.Why(ex); Services.BooLog.Error("load models", ex); }
            finally { CatalogLoader.IsBusy = false; Guide.Mood = Controls.GhostMood.Listening; }
        };
    }

    private Brush B(string key) => (Brush)FindResource(key);

    /// <summary>While the machine and the catalogue are checked: three pulsing grey cards, so the gap doesn't look empty.</summary>
    private void ShowSkeletons()
    {
        Picks.Children.Clear();
        Picks.Columns = 3;
        for (int i = 0; i < 3; i++)
        {
            var lines = new StackPanel();
            foreach (var (w, h, top) in new[] { (90.0, 10.0, 0.0), (150.0, 16.0, 12.0), (double.NaN, 10.0, 14.0), (120.0, 10.0, 8.0), (double.NaN, 30.0, 26.0) })
            {
                var bar = new Border { Height = h, Width = w, CornerRadius = new CornerRadius(h / 2), Margin = new Thickness(0, top, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
                if (double.IsNaN(w)) bar.HorizontalAlignment = HorizontalAlignment.Stretch;
                bar.SetResourceReference(Border.BackgroundProperty, "Panel3");
                lines.Children.Add(bar);
            }
            var card = new Border
            {
                Padding = new Thickness(18), Margin = new Thickness(i == 0 ? 0 : 6, 0, i == 2 ? 0 : 6, 0), CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1), MinHeight = 170, Child = lines,
            };
            card.SetResourceReference(Border.BackgroundProperty, "Panel2");
            card.SetResourceReference(Border.BorderBrushProperty, "Line");
            var pulse = new System.Windows.Media.Animation.DoubleAnimation(1, 0.45, TimeSpan.FromMilliseconds(850))
            {
                AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever, BeginTime = TimeSpan.FromMilliseconds(i * 140),
            };
            if (!SystemParameters.ClientAreaAnimation) pulse.Duration = TimeSpan.Zero;
            lines.BeginAnimation(OpacityProperty, pulse);
            Picks.Children.Add(card);
        }
    }

    private async Task LoadAsync()
    {
        var pcTask = Task.Run(LocalModels.ScanPc);
        var catalogTask = LocalModels.CatalogAsync();
        var haveTask = LocalModels.InstalledAsync();
        _pc = await pcTask;
        _catalog = await catalogTask;
        _have = await haveTask;
        _picks = LocalModels.Recommend(_catalog, _pc);

        PcText.Text = (_pc.HasGpu ? Loc.F("{0} with {1:0.#} GB", _pc.Gpu ?? Loc.T("Graphics card"), _pc.VramGB) : Loc.T("No dedicated graphics card (the AI will run on the processor)")) +
                      Loc.F(" · {0:0} GB of RAM · {1} cores", _pc.RamGB, _pc.Cores) +
                      (LocalModels.OllamaInstalled ? Loc.T(" · Ollama installed") : Loc.T(" · Ollama will be installed with the first model"));
        Render();
    }

    private void Render()
    {
        _actions.Clear();
        _modelLabels.Clear();
        Picks.Children.Clear();
        var tiers = new (LocalModel? Model, string Label, bool Recommended)[]
        {
            (_picks.Light, Loc.T("Plenty of headroom"), false),
            (_picks.Balanced, Loc.T("My pick for your PC"), true),
            (_picks.Max, Loc.T("At the limit"), false),
        };
        foreach (var (model, label, recommended) in tiers.Where(t => t.Model is not null))
            Picks.Children.Add(Card(model!, label, recommended));
        Picks.Columns = Math.Max(1, Picks.Children.Count);
        if (Picks.Children.Count == 0)
            Picks.Children.Add(new TextBlock
            {
                Text = Loc.T("This machine falls short for the models in the catalog. A subscription (Claude, ChatGPT…) or an API will work much better."),
                TextWrapping = TextWrapping.Wrap, Foreground = B("TextDim"),
            });

        AllList.Children.Clear();
        foreach (var m in _catalog.Where(m => m.Tools).DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(m => _have.Contains(m.Id)).ThenBy(m => m.MemoryGB))
        {
            var row = Row(m);
            row.Tag = m;
            AllList.Children.Add(row);
        }
        Filter();
        RenderWhere();
    }

    private void Filter()
    {
        var q = Query.Text.Trim();
        int shown = 0, installed = 0;
        foreach (FrameworkElement row in AllList.Children)
        {
            var model = (LocalModel)row.Tag;
            bool ready = _have.Contains(model.Id);
            if (ready) installed++;
            bool match = (InstalledOnly.IsChecked != true || ready)
                && (Compatible.IsChecked != true || LocalModels.Fit(model, _pc) != ModelFit.NoFit)
                && $"{model.Name} {model.Maker} {model.Id}".Contains(q, StringComparison.OrdinalIgnoreCase);
            row.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
            if (match) shown++;
        }
        InstalledButton.Content = Loc.F("Installed ({0})", installed);
        InstalledButton.Visibility = installed > 0 ? Visibility.Visible : Visibility.Collapsed;
        CatalogTitle.Text = Loc.F("Catalog ({0})", shown);
        NoMatches.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) { if (AllList != null) Filter(); }
    private void Filter_Click(object sender, RoutedEventArgs e) => Filter();
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        InstalledOnly.IsChecked = Compatible.IsChecked = false;
        Query.Clear();
        Filter();
    }
    private void Installed_Click(object sender, RoutedEventArgs e)
    {
        Reset_Click(sender, e);
        InstalledOnly.IsChecked = true;
        Filter();
        PageScroll.UpdateLayout();
        PageScroll.ScrollToVerticalOffset(PageScroll.VerticalOffset + CatalogHeader.TranslatePoint(new Point(), PageScroll).Y - 12);
    }

    private TextBlock ModelStatus(LocalModel m)
    {
        bool ready = _have.Contains(m.Id);
        var info = new TextBlock
        {
            Text = ready ? Loc.F("✓ Installed · {0}", FitText(m)) : Loc.F("{0:0.#} GB download · {1}", m.DownloadGB, FitText(m)),
            Foreground = B(LocalModels.Fit(m, _pc) == ModelFit.NoFit ? "Err" : ready ? "Ok" : "TextDim"),
            FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
        };
        if (!_modelLabels.TryGetValue(m.Id, out var labels)) _modelLabels[m.Id] = labels = [];
        labels.Add(info);
        return info;
    }

    private string FitText(LocalModel m) => LocalModels.Fit(m, _pc) switch
    {
        ModelFit.Fast => Loc.T("Fast on your machine"),
        ModelFit.Ok => Loc.T("Runs smoothly"),
        ModelFit.Slow => Loc.T("Slow: part of it runs on the processor"),
        _ => Loc.T("Doesn't fit your machine"),
    };

    // ───── A recommendation card ─────

    private FrameworkElement Card(LocalModel m, string label, bool recommended)
    {
        var card = new Border
        {
            Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 12, 0), Padding = new Thickness(18, 14, 18, 16),
            BorderBrush = recommended ? B("AccentLine") : Brushes.Transparent, BorderThickness = new Thickness(recommended ? 1.5 : 0),
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, FontSize = 12, FontWeight = FontWeights.Bold, Foreground = recommended ? B("AccentText") : B("TextDim") });
        stack.Children.Add(new TextBlock { Text = m.Name, FontSize = 18, FontWeight = FontWeights.ExtraBold, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock { Text = m.Maker, FontSize = 12.5, Foreground = B("TextDim") });
        stack.Children.Add(new TextBlock { Text = m.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), FontSize = 13.5, MinHeight = 56 });
        stack.Children.Add(new TextBlock { Text = Loc.F("Estimated memory · {0:0.#} GB", m.MemoryGB),
            FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = B("TextDim"), Margin = new Thickness(0,8,0,0) });
        stack.Children.Add(ModelStatus(m));
        stack.Margin = new Thickness(0,0,0,14);
        // The action at the very bottom: the three cards are the same height and their buttons line up
        var dock = new DockPanel();
        var action = Action(m, recommended);
        DockPanel.SetDock(action, Dock.Bottom);
        dock.Children.Add(action);
        dock.Children.Add(stack);
        card.Child = dock;
        return card;
    }

    private FrameworkElement Row(LocalModel m)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var action = Action(m, accent: false);
        action.Width = 190;
        DockPanel.SetDock(action, Dock.Right);
        row.Children.Add(action);
        var text = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        text.Children.Add(new TextBlock
        {
            Inlines = { new Run(m.Name) { FontWeight = FontWeights.Bold }, new Run("  " + m.Maker) { Foreground = B("TextDim"), FontSize = 12.5 } },
        });
        text.Children.Add(new TextBlock { Text = m.Description, TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = B("TextDim") });
        text.Children.Add(ModelStatus(m));
        row.Children.Add(text);
        return row;
    }

    /// <summary>The button (Install / Use) with its progress and errors below it, in place: no windows.</summary>
    private FrameworkElement Action(LocalModel m, bool accent)
    {
        var panel = new StackPanel();
        var installed = _have.Contains(m.Id);
        var button = new Button
        {
            Content = installed ? Loc.T("Use in the chat") : Loc.T("Install"),
            Style = (Style)FindResource(accent || installed ? "AccentButton" : "GhostButton"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = installed || LocalModels.Fit(m, _pc) != ModelFit.NoFit,
        };
        var loader = new Controls.BooLoader();
        var bar = new ProgressBar { Height = 6, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed, Maximum = 1 };
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0), Foreground = B("TextDim"), Visibility = Visibility.Collapsed };
        if (!_actions.TryGetValue(m.Id, out var views)) _actions[m.Id] = views = [];
        views.Add((button, bar, status, loader));
        button.Click += async (_, _) =>
        {
            if (_downloads.TryGetValue(m.Id, out var running)) { running.Cancel(); return; }
            if (_have.Contains(m.Id)) { Close(); if (!IsVisible) _use(m.Id); return; }
            if (!_moving) await InstallAsync(m);
        };
        panel.Children.Add(button);
        panel.Children.Add(bar);
        var progress = new DockPanel();
        progress.Children.Add(loader);
        progress.Children.Add(status);
        panel.Children.Add(progress);
        return panel;
    }

    private void BeginDownload(LocalModel m, CancellationTokenSource cts)
    {
        _downloads.Add(m.Id, cts);
        Guide.Mood = Controls.GhostMood.Thinking;
        WhereText.IsEnabled = false;
        foreach (var view in _actions[m.Id])
        {
            view.Loader.IsBusy = true;
            view.Button.Content = Loc.T("Cancel");
        }
    }

    private async Task InstallAsync(LocalModel m)
    {
        var views = _actions[m.Id];
        void Say(string text, bool error = false)
        {
            foreach (var view in views)
            {
                view.Status.Text = text;
                view.Status.Foreground = error ? B("Err") : B("TextDim");
                view.Status.Visibility = Visibility.Visible;
            }
        }

        // Space first: if it doesn't fit, say so right here and point to where to change it.
        var free = LocalModels.FreeGB(LocalModels.ModelsDir);
        if (free < m.DownloadGB + 1)
        {
            Say(Loc.F("It doesn't fit: it needs {0:0.#} GB and that drive has {1:0.#} left. Change the folder below.", m.DownloadGB, free), error: true);
            RenderWhere(highlight: true);
            return;
        }

        using var cts = new CancellationTokenSource();
        BeginDownload(m, cts);
        try
        {
            if (!LocalModels.OllamaInstalled)
            {
                Say(Loc.T("Installing Ollama in the window that opened… When it finishes, the download continues on its own."));
                await LocalModels.InstallOllamaAsync();
                if (!LocalModels.OllamaInstalled) { Say(Loc.T("Ollama wasn't installed. Press Install again, or install it from ollama.com."), error: true); return; }
            }
            cts.Token.ThrowIfCancellationRequested();
            Say(Loc.T("Starting Ollama…"));
            if (!await Services.Doctor.StartOllamaAsync(new Progress<string>()))
            {
                Say(Loc.T("Ollama won't start. Open it from the Start menu and press Install again."), error: true);
                return;
            }

            cts.Token.ThrowIfCancellationRequested();
            var started = DateTime.Now;
            Say(Loc.T("Starting the download…"));
            var error = await LocalModels.PullAsync(m.Id, new Progress<(long Done, long Total)>(p =>
            {
                if (p.Total <= 0 || !_downloads.TryGetValue(m.Id, out var current) || current != cts) return;
                double part = Math.Clamp((double)p.Done / p.Total, 0, 1);
                foreach (var view in views)
                {
                    view.Loader.IsBusy = false;
                    view.Bar.Visibility = Visibility.Visible;
                    view.Bar.Value = part;
                }
                var elapsed = (DateTime.Now - started).TotalSeconds;
                var left = part > 0.02 ? TimeSpan.FromSeconds(elapsed / part - elapsed) : (TimeSpan?)null;
                Say(Loc.F("{0:0.0} of {1:0.0} GB", p.Done / 1e9, p.Total / 1e9) +
                    (left is { } l ? (l.TotalMinutes >= 1 ? Loc.F(" · {0:0} min left", l.TotalMinutes) : Loc.T(" · less than a minute")) : ""));
            }), cts.Token);

            if (error is not null) { Say(error, error: !cts.IsCancellationRequested); return; }
            await _installed(m.Id);
            _have.Add(m.Id);
        }
        catch (OperationCanceledException) { Say(Loc.T("Cancelled.")); }
        catch (Exception ex) { Say(Services.Doctor.Why(ex), error: true); Services.BooLog.Error("install model", ex); }
        finally
        {
            _downloads.Remove(m.Id);
            bool ready = _have.Contains(m.Id);
            foreach (var view in views)
            {
                view.Loader.IsBusy = false;
                view.Bar.Visibility = Visibility.Collapsed;
                view.Button.Content = ready ? Loc.T("Use in the chat") : Loc.T("Install");
                if (ready)
                {
                    view.Button.Style = (Style)FindResource("AccentButton");
                    view.Status.Visibility = Visibility.Collapsed;
                }
            }
            if (ready)
            {
                foreach (var info in _modelLabels[m.Id])
                {
                    info.Text = Loc.F("✓ Installed · {0}", FitText(m));
                    info.Foreground = B("Ok");
                }
            }
            WhereText.IsEnabled = _downloads.Count == 0;
            if (_downloads.Count == 0) Guide.Mood = ready ? Controls.GhostMood.Excited : Controls.GhostMood.Listening;
            Filter();
            RenderWhere();
        }
    }
    // ───── Where they're downloaded ─────

    private void RenderWhere(bool highlight = false)
    {
        var dir = LocalModels.ModelsDir;
        var free = LocalModels.FreeGB(dir);
        WhereText.Inlines.Clear();
        WhereText.Inlines.Add(new Run(Loc.T("They download to ")));
        WhereText.Inlines.Add(new Run(dir) { FontFamily = (FontFamily)FindResource("Mono"), Foreground = B("Text") });
        WhereText.Inlines.Add(new Run(Loc.F(" · {0:0} GB free · ", free)));
        WhereText.Inlines.Add(Link(Loc.T("Change"), async () =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = Loc.T("Where to download the models"), Multiselect = false };
            if (dialog.ShowDialog(this) == true) await MoveTo(dialog.FolderName);
        }));

        // If the recommended one doesn't fit on that drive and another has room, suggest it (a link, not a question).
        double need = new[] { _picks.Balanced, _picks.Max, _picks.Light }.Where(x => x is not null && !_have.Contains(x.Id)).Select(x => x!.DownloadGB).DefaultIfEmpty(0).Max() + 1;
        if ((highlight || free < need + 10) && LocalModels.RoomierDrive(dir) is { } other && other.FreeGB > free + 10)
        {
            WhereText.Inlines.Add(new LineBreak());
            WhereText.Inlines.Add(new Run(free < need ? Loc.T("That's tight on space. ") : "") { Foreground = B("Err") });
            WhereText.Inlines.Add(Link(Loc.F("Use {0} ({1:0} GB free)", other.Dir, other.FreeGB), () => MoveTo(other.Dir)));
        }
        WhereText.Foreground = highlight ? B("Text") : B("TextDim");
    }

    private async Task MoveTo(string dir)
    {
        if (_moving || _downloads.Count != 0) return;
        _moving = true;
        Picks.IsEnabled = AllList.IsEnabled = WhereText.IsEnabled = false;
        try
        {
            await LocalModels.SetModelsDirAsync(dir);
            _have = await LocalModels.InstalledAsync(); // the previous folder's stuff is no longer shown
            Render();
            WhereText.Inlines.Add(new LineBreak());
            WhereText.Inlines.Add(new Run(Loc.T("What you'd already downloaded stays in the previous folder.")) { FontSize = 12 });
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            WhereText.Inlines.Add(new LineBreak());
            WhereText.Inlines.Add(new Run(Loc.F("That folder can't be used: {0}", ex.Message)) { Foreground = B("Err") });
        }
        finally { _moving = false; Picks.IsEnabled = AllList.IsEnabled = WhereText.IsEnabled = true; }
    }

    private Hyperlink Link(string text, Func<Task> click)
    {
        var link = new Hyperlink(new Run(text)) { Foreground = B("AccentText"), TextDecorations = null, Cursor = Cursors.Hand };
        link.Click += async (_, _) => await click();
        return link;
    }
}
