using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>A file with matches (the group header).</summary>
public sealed class SearchFileRow(string path, string rel, int count)
{
    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path);
    public string Folder { get; } = System.IO.Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
    public int Count { get; set; } = count;
    public string CountText => Count.ToString();
    public override string ToString() => $"{Name}, {Count}"; // what the screen reader reads
}

/// <summary>A match: the line with the found text highlighted.</summary>
public sealed class SearchHitRow
{
    public required string Path { get; init; }
    public required int Line { get; init; }       // 1…
    public required int Column { get; init; }     // 0… within the line
    public required int Length { get; init; }
    public required string Before { get; init; }
    public required string Match { get; init; }
    public required string After { get; init; }
    public string LineText => Line.ToString();
    public override string ToString() => $"{Line}: {Before}{Match}{After}";
}

/// <summary>
/// Search everything the window sees (Ctrl+Shift+F): the project and the added folders, and for open files
/// what's in the editor even if unsaved. With exact case, whole word or regular expression, and
/// filtering by file type («*.cs, *.xaml»). Searches as you type; Enter (or click) opens the file at that
/// line with the match selected, and F4 / Shift+F4 jump to the next or previous.
/// Lives in the bottom panel, in the «Search» tab next to «Terminal» (<see cref="View"/>).
/// </summary>
public sealed class ProjectSearch
{
    private const int MaxHits = 5000, MaxPerFile = 200;
    private const long MaxFileBytes = 2 * 1024 * 1024;

    private readonly FrameworkElement _host;
    private readonly Func<IReadOnlyList<string>> _roots;
    private readonly Func<IReadOnlyDictionary<string, string>> _unsaved;
    private readonly Action<SearchHitRow> _open;
    private readonly Action _close;
    private readonly TextBox _query, _include;
    private readonly ToggleButton _case, _word, _regex;
    private readonly TextBlock _status;
    private readonly Controls.BooLoader _loader = new();
    private readonly ListBox _list;
    private readonly System.Collections.ObjectModel.ObservableCollection<object> _items = [];
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private CancellationTokenSource? _cts;
    private List<SearchHitRow> _hits = [];
    private int _current = -1;

    public ProjectSearch(FrameworkElement host, Func<IReadOnlyList<string>> roots,
        Func<IReadOnlyDictionary<string, string>> unsaved, Action<SearchHitRow> open, Action close)
    {
        _host = host;
        _roots = roots;
        _unsaved = unsaved;
        _open = open;
        _close = close;

        _query = Box(Loc.T("Search in the project"), 15);
        _include = Box(Loc.T("Only in (e.g. *.cs, *.xaml)"), 13);
        _include.Width = 230;
        _include.Margin = new Thickness(8, 0, 0, 0);
        _case = Toggle(Loc.T("Aa"), Loc.T("Match case (Alt+C)"));
        _word = Toggle("ab", Loc.T("Whole words only (Alt+W)"));
        _regex = Toggle(".*", Loc.T("Regular expression (Alt+R)"));
        foreach (var t in new[] { _case, _word, _regex }) { t.Checked += (_, _) => Search(); t.Unchecked += (_, _) => Search(); }
        _query.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); QueryChanged?.Invoke(); };
        _include.TextChanged += (_, _) => { _debounce.Stop(); _debounce.Start(); };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Search(); };

        _status = new TextBlock { FontSize = 12, Margin = new Thickness(4, 6, 4, 4), TextTrimming = TextTrimming.CharacterEllipsis };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");

        _list = new ListBox
        {
            ItemsSource = _items, BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Focusable = false,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        AddTemplates(_list);
        _list.PreviewMouseLeftButtonUp += (_, e) =>
        {
            // Clicking on the text delivers a piece of the text (a Run), which isn't a FrameworkElement:
            // its DataContext has to be checked too (before, clicking on the matched line did nothing).
            var row = e.OriginalSource switch
            {
                FrameworkElement fe => fe.DataContext,
                FrameworkContentElement fce => fce.DataContext,
                _ => null,
            };
            if (row is SearchHitRow hit) OpenHit(hit);
            else if (row is SearchFileRow file && _hits.FirstOrDefault(h => h.Path == file.Path) is { } first) OpenHit(first);
        };

        // On top, in one row: what to search, Aa · ab · .*, and in which files. Below, the status and the results.
        var toggles = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        toggles.Children.Add(_case);
        toggles.Children.Add(_word);
        toggles.Children.Add(_regex);
        var top = new DockPanel();
        var include = WithHint(_include, Loc.T("Only in… (*.cs, *.xaml)"));
        DockPanel.SetDock(include, Dock.Right);
        DockPanel.SetDock(toggles, Dock.Right);
        top.Children.Add(include);
        top.Children.Add(toggles);
        top.Children.Add(WithHint(_query, Loc.T("Search the whole project (Enter opens, F4 the next one)")));

        var panel = new DockPanel { Margin = new Thickness(4, 2, 4, 0) };
        DockPanel.SetDock(top, Dock.Top);
        var summary = new DockPanel();
        summary.Children.Add(_loader);
        summary.Children.Add(_status);
        DockPanel.SetDock(summary, Dock.Top);
        panel.Children.Add(top);
        panel.Children.Add(summary);
        panel.Children.Add(_list);
        panel.PreviewKeyDown += OnKey;
        View = panel;
    }

    /// <summary>What goes in the bottom panel.</summary>
    public FrameworkElement View { get; }

    public bool HasResults => _hits.Count > 0;

    /// <summary>Something is typed in the search (the «Search» tab only shows then, or with the panel open).</summary>
    public bool HasQuery => _query.Text.Length > 0;

    /// <summary>The search was typed or cleared.</summary>
    public event Action? QueryChanged;

    /// <summary>When showing the panel: cursor in the search, with <paramref name="text"/> (the editor's selection) if given.</summary>
    public void Open(string? text = null)
    {
        if (!string.IsNullOrEmpty(text) && !text.Contains('\n')) _query.Text = text;
        _host.Dispatcher.BeginInvoke(() => { _query.Focus(); Keyboard.Focus(_query); _query.SelectAll(); }, DispatcherPriority.Input);
        if (_hits.Count == 0 && _query.Text.Length > 0) Search();
    }

    /// <summary>F4 / Shift+F4: the next or previous match of the last search, without opening the panel.</summary>
    public void Step(int dir)
    {
        if (_hits.Count == 0) return;
        _current = ((_current < 0 ? (dir > 0 ? -1 : 0) : _current) + dir + _hits.Count) % _hits.Count;
        _list.SelectedItem = _hits[_current];
        _list.ScrollIntoView(_hits[_current]);
        _open(_hits[_current]);
    }

    // ─────────────────────────── Keyboard ───────────────────────────

    private void OnKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt)
        {
            if (key == Key.C) { _case.IsChecked = !_case.IsChecked; e.Handled = true; }
            else if (key == Key.W) { _word.IsChecked = !_word.IsChecked; e.Handled = true; }
            else if (key == Key.R) { _regex.IsChecked = !_regex.IsChecked; e.Handled = true; }
            return;
        }
        switch (key)
        {
            case Key.Escape: _close(); e.Handled = true; break;
            case Key.Down: Move(+1); e.Handled = true; break;
            case Key.Up: Move(-1); e.Handled = true; break;
            case Key.PageDown: Move(+10); e.Handled = true; break;
            case Key.PageUp: Move(-10); e.Handled = true; break;
            case Key.Enter:
                if (_list.SelectedItem is SearchHitRow hit) OpenHit(hit);
                else if (_hits.Count > 0) OpenHit(_hits[0]);
                e.Handled = true;
                break;
        }
    }

    private void Move(int by)
    {
        if (_hits.Count == 0) return;
        int i = _list.SelectedItem is SearchHitRow h ? _hits.IndexOf(h) : -1;
        i = Math.Clamp(i + by, 0, _hits.Count - 1);
        _list.SelectedItem = _hits[i];
        _list.ScrollIntoView(_hits[i]);
    }

    /// <summary>The panel stays open with the results (like in IDEs); focus goes to the file.</summary>
    private void OpenHit(SearchHitRow hit)
    {
        _current = _hits.IndexOf(hit);
        _list.SelectedItem = hit;
        _open(hit);
    }

    // ─────────────────────────── Search ───────────────────────────

    private void Search()
    {
        _cts?.Cancel();
        _loader.IsBusy = false;
        _items.Clear();
        _hits = [];
        _current = -1;
        var q = _query.Text;
        if (q.Length == 0) { _status.Text = Loc.T("Type what you're looking for. It searches every folder in this window, including what you haven't saved."); return; }

        Regex rx;
        try
        {
            var pattern = _regex.IsChecked == true ? q : Regex.Escape(q);
            if (_word.IsChecked == true) pattern = $@"(?<![\w]){pattern}(?![\w])";
            rx = new Regex(pattern, (_case.IsChecked == true ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        }
        catch (ArgumentException ex) { _status.Text = Loc.T("The regular expression isn't valid: ") + ex.Message; return; }

        var filters = _include.Text.Split(',', ';', ' ').Select(f => f.Trim()).Where(f => f.Length > 0).Select(Glob).ToList();
        var roots = _roots();
        var unsaved = _unsaved();
        var cts = _cts = new CancellationTokenSource();
        var token = cts.Token;
        var clock = Stopwatch.StartNew();
        _loader.IsBusy = true;
        _status.Text = Loc.T("Searching…");

        // Results arrive in batches: they show while it keeps searching.
        var pending = new List<(SearchFileRow File, List<SearchHitRow> Hits)>();
        int files = 0, scanned = 0;
        bool capped = false;
        var flush = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        void Flush(bool final)
        {
            List<(SearchFileRow, List<SearchHitRow>)> batch;
            lock (pending) { batch = [.. pending]; pending.Clear(); }
            if (token.IsCancellationRequested) { flush.Stop(); return; }
            foreach (var (file, hits) in batch)
            {
                _items.Add(file);
                foreach (var h in hits) { _items.Add(h); _hits.Add(h); }
            }
            if (_list.SelectedItem is null && _hits.Count > 0) _list.SelectedItem = _hits[0];
            _status.Text = final
                ? (_hits.Count == 0 ? Loc.F("Nothing in {0} files.", scanned) :
                    (_hits.Count == 1 ? Loc.F("1 match in {0}", files == 1 ? Loc.T("1 file") : Loc.F("{0} files", files))
                                      : Loc.F("{0} matches in {1}", _hits.Count, files == 1 ? Loc.T("1 file") : Loc.F("{0} files", files))) +
                    (capped ? Loc.F(" (stopping at {0})", MaxHits) : "") + Loc.F(" · {0} files checked in {1:0.0} s · ↑↓ and Enter to open", scanned, clock.Elapsed.TotalSeconds))
                : Loc.F("Searching… {0} matches in {1} files", _hits.Count, scanned);
            if (final) { flush.Stop(); _loader.IsBusy = false; }
        }
        flush.Tick += (_, _) => Flush(false);
        flush.Start();

        _ = Task.Run(() =>
        {
            int total = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            foreach (var path in Boo.Workspace.ProjectFiles.Enumerate(root))
            {
                if (token.IsCancellationRequested || capped) break; // the cap applies to all folders, not just the first
                if (!seen.Add(path)) continue;
                var rel = Path.GetRelativePath(roots.Count > 1 ? Path.GetDirectoryName(root) ?? root : root, path);
                if (filters.Count > 0 && !filters.Any(f => f.IsMatch(Path.GetFileName(path)) || f.IsMatch(rel.Replace('\\', '/')))) continue;
                var text = unsaved.TryGetValue(path, out var open) ? open : Read(path);
                Interlocked.Increment(ref scanned);
                if (text is null) continue;

                var hits = new List<SearchHitRow>();
                try
                {
                    foreach (var (line, number) in Lines(text))
                    {
                        foreach (Match m in rx.Matches(line))
                        {
                            if (m.Length == 0) continue;
                            hits.Add(Hit(path, number, line, m.Index, m.Length));
                            if (hits.Count >= MaxPerFile) break;
                        }
                        if (hits.Count >= MaxPerFile) break;
                    }
                }
                catch (RegexMatchTimeoutException) { continue; }
                if (hits.Count == 0) continue;
                Interlocked.Increment(ref files);
                lock (pending) pending.Add((new SearchFileRow(path, rel, hits.Count), hits));
                total += hits.Count;
                if (total >= MaxHits) { capped = true; break; }
            }
        }, token).ContinueWith(_ => _host.Dispatcher.InvokeAsync(() => { if (!token.IsCancellationRequested) Flush(true); }), TaskScheduler.Default);
    }

    private static string? Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes) return null;
            var bytes = File.ReadAllBytes(path);
            if (Boo.Workspace.ProjectFiles.LooksBinary(bytes)) return null;
            return Checkpoint.Decode(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<(string Line, int Number)> Lines(string text)
    {
        int n = 1, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            int end = i > start && text[i - 1] == '\r' ? i - 1 : i;
            yield return (text[start..end], n++);
            start = i + 1;
        }
        if (start <= text.Length) yield return (text[start..].TrimEnd('\r'), n);
    }

    /// <summary>The line trimmed so the match shows, without indentation and with «…» if long.</summary>
    private static SearchHitRow Hit(string path, int number, string line, int index, int length)
    {
        int lead = 0;
        while (lead < index && char.IsWhiteSpace(line[lead])) lead++;
        var before = line[lead..index];
        if (before.Length > 50) before = Loc.T("…") + before[^49..];
        var match = line.Substring(index, Math.Min(length, 200));
        var after = line[(index + length)..];
        if (after.Length > 120) after = after[..120] + Loc.T("…");
        return new SearchHitRow { Path = path, Line = number, Column = index, Length = length, Before = before, Match = match, After = after };
    }

    /// <summary>«*.cs» → Regex. Without wildcards, it means «contains» («tests» finds src/tests/…).</summary>
    private static Regex Glob(string f)
    {
        if (!f.Contains('*') && !f.Contains('?')) return new Regex(Regex.Escape(f), RegexOptions.IgnoreCase);
        var rx = "^" + Regex.Escape(f.Replace('\\', '/')).Replace(@"\*\*/", "(.*/)?").Replace(@"\*", "[^/]*").Replace(@"\?", ".") + "$";
        return new Regex(rx, RegexOptions.IgnoreCase);
    }

    // ─────────────────────────── Pieces ───────────────────────────

    private static TextBox Box(string label, double size)
    {
        var box = new TextBox { FontSize = size, Padding = new Thickness(10, 7, 10, 7) };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        box.Tag = label; // BooSight-style hint text, if it has one
        box.ToolTip = label;
        return box;
    }

    /// <summary>The box with its grey hint text while empty.</summary>
    private static Grid WithHint(TextBox box, string hint)
    {
        var text = new TextBlock { Text = hint, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, FontSize = box.FontSize,
            Margin = new Thickness(box.Padding.Left + 3, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        box.TextChanged += (_, _) => text.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var grid = new Grid { Width = box.Width, Margin = box.Margin };
        box.ClearValue(FrameworkElement.WidthProperty);
        box.Margin = new Thickness(0);
        grid.Children.Add(box);
        grid.Children.Add(text);
        return grid;
    }

    private static ToggleButton Toggle(string text, string tip)
    {
        var t = new ToggleButton { Content = text, ToolTip = tip, Width = 34, Height = 30, Margin = new Thickness(4, 0, 0, 0), Focusable = false, FontWeight = FontWeights.Bold };
        t.SetResourceReference(FrameworkElement.StyleProperty, "SearchToggle");
        System.Windows.Automation.AutomationProperties.SetName(t, tip);
        return t;
    }

    /// <summary>Row templates: file header and line with the match highlighted.</summary>
    private static void AddTemplates(ListBox list)
    {
        const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' xmlns:ws='clr-namespace:Boo.Workspace;assembly=BooSight'";
        var file = (DataTemplate)XamlReader.Parse($@"
<DataTemplate {ns} DataType='{{x:Type ws:SearchFileRow}}'>
  <DockPanel Margin='2,8,6,2'>
    <Border DockPanel.Dock='Right' CornerRadius='8' Padding='7,0,7,1' Background='{{DynamicResource Panel3}}' VerticalAlignment='Center'>
      <TextBlock Text='{{Binding CountText}}' FontSize='11.5' Foreground='{{DynamicResource TextDim}}'/>
    </Border>
    <TextBlock TextTrimming='CharacterEllipsis' VerticalAlignment='Center'>
      <Run Text='{{Binding Name, Mode=OneWay}}' FontWeight='Bold' Foreground='{{DynamicResource Text}}'/>
      <Run Text='  '/>
      <Run Text='{{Binding Folder, Mode=OneWay}}' FontSize='12' Foreground='{{DynamicResource TextFaint}}'/>
    </TextBlock>
  </DockPanel>
</DataTemplate>");
        var hit = (DataTemplate)XamlReader.Parse($@"
<DataTemplate {ns} DataType='{{x:Type ws:SearchHitRow}}'>
  <DockPanel Margin='14,1,6,1'>
    <TextBlock DockPanel.Dock='Left' Width='44' Text='{{Binding LineText}}' FontSize='12' Foreground='{{DynamicResource TextFaint}}'
               FontFamily='{{DynamicResource Mono}}' VerticalAlignment='Center' TextAlignment='Right' Margin='0,0,10,0'/>
    <TextBlock TextTrimming='CharacterEllipsis' FontFamily='{{DynamicResource Mono}}' FontSize='12.5' Foreground='{{DynamicResource TextDim}}' VerticalAlignment='Center'>
      <Run Text='{{Binding Before, Mode=OneWay}}'/><Run Text='{{Binding Match, Mode=OneWay}}' FontWeight='Bold'
           Foreground='{{DynamicResource OnAccent}}' Background='{{DynamicResource Accent}}'/><Run Text='{{Binding After, Mode=OneWay}}'/>
    </TextBlock>
  </DockPanel>
</DataTemplate>");
        // Rows without Windows' grey box: the selected one with the theme's background, like the rest of BooSight.
        list.ItemContainerStyle = (Style)XamlReader.Parse($@"
<Style {ns} TargetType='ListBoxItem'>
  <Setter Property='Padding' Value='0'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ListBoxItem'>
        <Border x:Name='b' Background='Transparent' CornerRadius='6'><ContentPresenter/></Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='{{DynamicResource HoverWash}}'/></Trigger>
          <Trigger Property='IsSelected' Value='True'><Setter TargetName='b' Property='Background' Value='{{DynamicResource Panel3}}'/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>");
        list.Resources.Add(new DataTemplateKey(typeof(SearchFileRow)), file);
        list.Resources.Add(new DataTemplateKey(typeof(SearchHitRow)), hit);
    }
}
