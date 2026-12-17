using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Ai;

namespace Boo.Views;

/// <summary>
/// Usage panel: how much context this project's Claude Code session takes, what fills it (reads, commands,
/// screenshots…) and how much has been spent. Updates itself while open.
/// </summary>
public partial class TokensWindow : Window
{
    /// <summary>From here it's advised to save the handoff and run /clear.</summary>
    public const double AdvicePercent = 50;

    private readonly string _root;
    private readonly string _project;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _loading;
    private bool _followLatest = true;

    public TokensWindow(string root)
    {
        _root = root;
        _project = new DirectoryInfo(root).Name;
        InitializeComponent();
        TitleText.Text = Loc.F("Token usage · {0}", _project);
        FillSessions();
        Refresh();
        _timer.Tick += (_, _) => { if (IsVisible && WindowState != WindowState.Minimized) Refresh(); };
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public static void Open(Window? owner, string root)
    {
        var w = new TokensWindow(root);
        if (owner is { IsVisible: true }) w.Owner = owner; else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        w.Show();
    }

    private void FillSessions()
    {
        var sessions = ClaudeSessions.Sessions(_root);
        // If there are no new sessions, the list is left as is: rebuilding it would close the dropdown you have open.
        SessionBox.Visibility = sessions.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (SessionBox.IsDropDownOpen) return;
        if (sessions.Select(f => f.FullName).SequenceEqual(SessionBox.Items.Cast<ComboBoxItem>().Select(c => (string)c.Tag))) return;
        _loading = true;
        var selected = (SessionBox.SelectedItem as ComboBoxItem)?.Tag as string;
        SessionBox.Items.Clear();
        for (int i = 0; i < sessions.Count; i++)
        {
            var f = sessions[i];
            var when = f.LastWriteTime.Date == DateTime.Today ? Loc.F("today {0:HH:mm}", f.LastWriteTime) : f.LastWriteTime.ToString(Loc.T("MMM d HH:mm"));
            SessionBox.Items.Add(new ComboBoxItem { Content = i == 0 ? Loc.F("The latest · {0}", when) : when, Tag = f.FullName });
        }
        SessionBox.SelectedItem = SessionBox.Items.Cast<ComboBoxItem>().FirstOrDefault(c => !_followLatest && (string)c.Tag == selected)
                                  ?? SessionBox.Items.Cast<ComboBoxItem>().FirstOrDefault();
        SessionBox.Visibility = SessionBox.Items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _loading = false;
    }

    private void Session_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _followLatest = SessionBox.SelectedIndex <= 0;
        Refresh();
    }

    private bool _refreshing;
    private (string? File, long Length, DateTime Written) _shown;

    private async void Refresh()
    {
        if (_refreshing) return;
        if (_followLatest) FillSessions(); // a new session (after /clear) becomes the one being watched
        var file = (SessionBox.SelectedItem as ComboBoxItem)?.Tag as string;
        // Every 3 s: only reread if the session changed, and off the window thread (it can weigh megabytes).
        var info = file is null ? null : new FileInfo(file);
        var stamp = (file, info?.Exists == true ? info.Length : -1, info?.Exists == true ? info.LastWriteTimeUtc : default);
        if (stamp == _shown && file is not null) return;
        SessionUsage? s;
        BooSightSpend? boo = null;
        _refreshing = true;
        try
        {
            s = file is null ? null : await Task.Run(() => ClaudeSessions.Analyze(file, _root));
            if (file is not null) boo = await Task.Run(() => ClaudeSessions.AnalyzeBooSight(file));
        }
        finally { _refreshing = false; }
        _shown = stamp;
        Body.Visibility = s is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = s is null ? Visibility.Visible : Visibility.Collapsed;
        if (s is null)
        {
            SubText.Text = "";
            EmptyText.Text = Loc.F("There are no Claude Code sessions in {0} yet. When you work with it (here or in the terminal), they'll show up on their own.", _project);
            return;
        }
        Show(s);
        ShowBooSight(boo);
    }

    private void ShowBooSight(BooSightSpend? b)
    {
        BooSpendList.Children.Clear();
        if (b is null || (b.Tools.Count == 0 && b.AddedMessages == 0))
        {
            BooSpendText.Text = Loc.T("The AI hasn't used BooSight in this session.");
            return;
        }
        int calls = b.Tools.Sum(t => t.Calls), sub = b.Tools.Sum(t => t.SubagentCalls);
        BooSpendText.Text = Loc.F("~{0} tokens in {1} calls", Tk(b.TotalTokens), calls) +
                            (sub > 0 ? Loc.F(" ({0} from subagents)", sub) : "") +
                            Loc.T(". What the AI writes in explain_decision is the most expensive part: the detail level and the subagents setting decide it.");
        long max = Math.Max(1, Math.Max(b.AddedTokens, b.Tools.Select(t => t.Tokens).DefaultIfEmpty(1).Max()));
        foreach (var t in b.Tools)
        {
            var extra = (t.Calls == 1 ? Loc.T("1 call") : Loc.F("{0} calls", t.Calls)) +
                        (t.SubagentCalls > 0 ? Loc.F(", {0} from subagents", t.SubagentCalls) : "") +
                        (t.ImageTokens > 0 ? Loc.F(" · images ~{0}", Tk(t.ImageTokens)) : "");
            BooSpendList.Children.Add(Row(t.Tool, t.Tokens, b.TotalTokens, max, "", extra, mono: true));
        }
        if (b.AddedMessages > 0)
            BooSpendList.Children.Add(Row(Loc.T("Added to your messages (tasks and browser)"), b.AddedTokens, b.TotalTokens, max, "",
                b.AddedMessages == 1 ? Loc.T("in 1 message") : Loc.F("in {0} messages", b.AddedMessages)));
    }

    private void Show(SessionUsage s)
    {
        SubText.Text = (s.FirstPrompt?.Split(["[Contexto:", "[Context:"], StringSplitOptions.None)[0].Trim() is { Length: > 0 } p ? $"«{Cut(p, 90)}» · " : "") + // without the context BooSight adds
                       Loc.F("since {0:HH:mm}{1}", s.Started, (s.Started.Date != DateTime.Today ? Loc.F(" on {0:M/d}", s.Started) : "")) +
                       Loc.F(" · last reply {0}", Ago(s.LastActivity)) + (s.Model is null ? "" : $" · {s.Model}");

        // ── Context ──
        PercentText.Text = $"{s.Percent:0} %";
        ContextText.Text = Loc.F("{0} of {1} tokens · {2} replies", Tk(s.ContextTokens), Tk(s.ContextWindow), s.Turns) +
                           (s.Compactions > 0 ? (s.Compactions == 1 ? Loc.T(" · compacted once") : Loc.F(" · compacted {0} times", s.Compactions)) : "");
        _percent = s.Percent;
        SizeBar();
        ContextBar.Background = (Brush)FindResource(s.Percent >= 75 ? "Err" : s.Percent >= AdvicePercent ? "AccentLine" : "Ok");
        AdviceRow.Visibility = s.Percent >= AdvicePercent ? Visibility.Visible : Visibility.Collapsed;
        AdviceText.Text = s.Percent >= 75
            ? Loc.T("It's very full: save the handoff and run /clear before it compacts on its own.")
            : Loc.T("Over 50%: a good time to save the handoff and run /clear.");

        // ── What fills it ──
        CategoryList.Children.Clear();
        long max = Math.Max(1, s.Categories.Select(c => c.Tokens).DefaultIfEmpty(1).Max());
        foreach (var c in s.Categories)
            CategoryList.Children.Add(Row(c.Name, c.Tokens, s.ContextTokens, max, c.Hint, c.Count > 1 && c.Name != Loc.T("Fixed at the start") ? Loc.F("{0} times", c.Count) : null));

        ItemList.Children.Clear();
        if (s.TopItems.Count == 0)
            ItemList.Children.Add(new TextBlock { Text = Loc.T("It hasn't read or run anything yet."), Style = (Style)FindResource("Dim") });
        long maxItem = Math.Max(1, s.TopItems.Select(i => i.Tokens).DefaultIfEmpty(1).Max());
        foreach (var i in s.TopItems.Where(i => i.Tokens > 0))
            ItemList.Children.Add(Row(i.Label, i.Tokens, s.ContextTokens, maxItem, i.Category, i.Count > 1 ? $"×{i.Count}" : null, mono: true));

        // ── Usage ──
        SpendGrid.Children.Clear();
        SpendGrid.Children.Add(Stat(Loc.T("New@@m"), s.SpentFresh, Loc.T("What the model reads for the first time")));
        SpendGrid.Children.Add(Stat(Loc.T("To the cache"), s.SpentCacheWrite, Loc.T("What's stored in the cache to reuse it")));
        SpendGrid.Children.Add(Stat(Loc.T("From the cache"), s.SpentCacheRead, Loc.T("What's read again in every reply")));
        SpendGrid.Children.Add(Stat(Loc.T("Written"), s.SpentOutput, Loc.T("What the AI writes")));
        SpendGrid.Children.Add(Stat(Loc.T("Subagents"), s.SubagentTokens, Loc.T("What subagents use in their own context")));
    }

    private double _percent;

    private void ContextTrack_SizeChanged(object sender, SizeChangedEventArgs e) => SizeBar();

    private void SizeBar() => ContextBar.Width = Math.Max(4, ContextTrack.ActualWidth * _percent / 100);

    private FrameworkElement Row(string name, long tokens, long total, long max, string hint, string? extra, bool mono = false)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10), ToolTip = string.IsNullOrWhiteSpace(hint) ? null : hint };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });

        var label = new StackPanel();
        label.Children.Add(new TextBlock
        {
            Text = name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = mono ? (FontFamily)FindResource("Mono") : FontFamily, FontSize = mono ? 12.5 : 14,
        });
        var sub = string.Join(" · ", new[] { mono ? hint : null, extra }.Where(x => !string.IsNullOrEmpty(x)));
        if (sub.Length > 0) label.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = (Brush)FindResource("TextDim") });
        grid.Children.Add(label);

        var track = new Grid { Height = 6, Margin = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(3), Background = (Brush)FindResource("Panel3") });
        var fill = new Border { CornerRadius = new CornerRadius(3), Background = (Brush)FindResource("AccentLine"), HorizontalAlignment = HorizontalAlignment.Left };
        track.SizeChanged += (_, _) => fill.Width = Math.Max(2, track.ActualWidth * tokens / max);
        track.Children.Add(fill);
        Grid.SetColumn(track, 1);
        grid.Children.Add(track);

        var value = new TextBlock
        {
            Text = $"{Tk(tokens)}  ·  {(total > 0 ? tokens * 100.0 / total : 0):0} %", HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.Bold,
        };
        Grid.SetColumn(value, 2);
        grid.Children.Add(value);
        return grid;
    }

    private FrameworkElement Stat(string name, long tokens, string tip)
    {
        var card = new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(14, 10, 14, 12), ToolTip = tip };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = Tk(tokens), FontSize = 20, FontWeight = FontWeights.ExtraBold });
        stack.Children.Add(new TextBlock { Text = name, FontSize = 12, Foreground = (Brush)FindResource("TextDim") });
        card.Child = stack;
        return card;
    }

    private void Handoff_Click(object sender, RoutedEventArgs e) => HandoffWindow.Open(this, _project);

    /// <summary>12,345 → «12.3k».</summary>
    public static string Tk(long n) => n switch
    {
        < 1000 => n.ToString(),
        < 1_000_000 => $"{n / 1000.0:0.#} k",
        _ => $"{n / 1_000_000.0:0.##} M",
    };

    private static string Cut(string s, int n) { s = s.ReplaceLineEndings(" ").Trim(); return s.Length > n ? s[..(n - 1)] + Loc.T("…") : s; }

    private static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        return d.TotalSeconds < 60 ? Loc.T("a moment ago") : d.TotalMinutes < 60 ? Loc.F("{0:0} min ago", d.TotalMinutes)
             : d.TotalHours < 24 ? Loc.F("{0:0} h ago", d.TotalHours) : $"el {t:d/M}";
    }
}
