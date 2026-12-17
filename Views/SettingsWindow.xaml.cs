using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Boo.Services;
using Boo.Workspace;

namespace Boo.Views;

/// <summary>
/// Settings (Ctrl+,): appearance, editor, terminal, shortcuts and notifications. Each change is saved instantly with
/// <see cref="SettingsStore.Save"/>, and open windows apply it when they receive <see cref="SettingsStore.Changed"/>.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsStore _settings;
    private readonly List<CommandCatalog.Item> _commands;
    private bool _loading = true;

    /// <param name="commands">Extra commands that only exist with a project open (tools, git…). The usual ones show the same without a project.</param>
    /// <param name="section">«appearance», «editor», «terminal», «shortcuts», «notifications» or «about».</param>
    public SettingsWindow(SettingsStore settings, IEnumerable<PaletteCommand>? commands = null, string? section = null)
    {
        _settings = settings;
        _commands = CommandCatalog.All
            .Concat((commands ?? []).Where(c => !c.Id.StartsWith("home.") && c.Id != "boo.import" && c.Id != "boo.settings")
                .Select(c => new CommandCatalog.Item(c.Id, c.Title, c.Group)))
            .GroupBy(c => c.Id).Select(g => g.First()) // the catalogue name wins («Vim mode: turn on or off»)
            .OrderBy(c => c.Group).ThenBy(c => c.Title).ToList();
        InitializeComponent();
        Fill();
        FillAbout();
        GoTo(section);
        _loading = false;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); }; // Esc closes (shortcut capture takes it first)
    }

    private static SettingsWindow? _open;

    /// <summary>Opens Settings (or brings the open one to the front) at the requested section. Not modal: you see the change as you make it.</summary>
    public static void Open(Window? owner, SettingsStore settings, IEnumerable<PaletteCommand>? commands = null, string? section = null)
    {
        if (_open is { } w)
        {
            w.GoTo(section);
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
            return;
        }
        _open = new SettingsWindow(settings, commands, section);
        if (owner is { IsVisible: true }) _open.Owner = owner; else _open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _open.Closed += (_, _) => _open = null;
        _open.Show();
    }

    // ───── About and privacy ─────

    private void FillAbout()
    {
        AboutVersion.Text = Loc.F("{0} · free for Windows", Services.NewsFeed.Label);
        bool official = Services.Extensions.All.Count > 0; // the official build ships the extension that sends the count and the reports
        var points = new List<(string Title, string Text)>
        {
            (Loc.T("Your code, your explanations and your conversations"),
             Loc.T("They stay on your PC, in the data folder: explanations, conversations, attachments, the copies used to undo the AI's changes, settings and API keys (encrypted with your Windows user). BooSight doesn't upload them anywhere.")),
            (Loc.T("What the AI you choose receives"),
             Loc.T("Its provider (Anthropic, OpenAI, Google…) receives what you write and attach, the files of the project the AI decides to read, the output of the commands it runs, the conversation, the project's instructions, the earlier explanations it looks up, what it sees in the built-in browser and the terminals you share with it. It handles them under its own terms. With a local model (Ollama, LM Studio) none of it leaves your PC.")),
        };
        if (official)
        {
            points.Add((Loc.T("A usage count, once a day, if you allow it"),
                Loc.T("A random ID for this computer (not derived from your name or your account), the BooSight version, the language, the Windows version, the AI provider you use and, as numbers only, how many projects you opened, how many times you saved and how many times the AI worked. No names, no paths, no code.")));
            points.Add((Loc.T("Crash reports, if you allow them"),
                Loc.T("If BooSight fails or closes suddenly, it sends the error and what was going on, without paths (just the file name), without your Windows user name and without emails.")));
        }
        else
        {
            points.Add((Loc.T("Nothing else"),
                Loc.T("This version sends no usage count and no crash reports: crashes are saved in the data folder and never leave your PC.")));
        }
        points.Add((Loc.T("“Problem or idea”"),
            Loc.T("Only when you send it. Your email goes only if you type it, and technical details only if you tick the box.")));
        if (official)
        {
            // Consent, each thing separately: until the first answer they're unticked and nothing is sent.
            var usage = new CheckBox { Content = Loc.T("Send the daily usage count"), IsChecked = _settings.Current.SendUsage == true, Margin = new Thickness(0, 14, 0, 0) };
            var crashes = new CheckBox { Content = Loc.T("Send crash reports"), IsChecked = _settings.Current.SendCrashReports == true, Margin = new Thickness(0, 6, 0, 0) };
            usage.Click += (_, _) => DiagnosticsConsent.Set(_settings, usage.IsChecked == true, null);
            crashes.Click += (_, _) => DiagnosticsConsent.Set(_settings, null, crashes.IsChecked == true);
            Dispatcher.BeginInvoke(() => { PrivacyList.Children.Add(usage); PrivacyList.Children.Add(crashes); });
        }
        foreach (var (title, text) in points)
        {
            var row = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
            var body = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
            body.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            row.Children.Add(body);
            PrivacyList.Children.Add(row);
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateButton.IsEnabled = false;
        UpdateStatus.Visibility = Visibility.Visible;
        UpdateStatus.Text = Loc.T("Checking…");
        try { UpdateStatus.Text = await Updater.CheckNowAsync(Application.Current); }
        catch (Exception ex) { BooLog.Error("check for updates", ex); UpdateStatus.Text = Loc.T("Couldn't check."); }
        finally { UpdateButton.IsEnabled = true; }
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.DataDir);

    private void OpenLog_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.In("boosight.log"));

    private void OpenPrivacy_Click(object sender, RoutedEventArgs e) => OpenPath(Loc.IsEnglish ? "https://boosight.com/privacy/" : "https://boosight.com/privacidad/");

    private void OpenTerms_Click(object sender, RoutedEventArgs e) => OpenPath(Loc.IsEnglish ? "https://boosight.com/terms/" : "https://boosight.com/condiciones/");

    /// <summary>The license and the third-party notices, as plain text (a .md may have no program associated).</summary>
    private void OpenLicenses_Click(object sender, RoutedEventArgs e)
    {
        var file = System.IO.Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.md");
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe") { ArgumentList = { file }, UseShellExecute = false }); }
        catch (Exception ex) { BooLog.Error("open the licenses", ex); }
    }

    private static void OpenPath(string path)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { BooLog.Error("open " + System.IO.Path.GetFileName(path), ex); }
    }

    public void GoTo(string? section)
    {
        if (section is null) return;
        foreach (TabItem tab in Tabs.Items)
            if (string.Equals(tab.Tag as string, section, StringComparison.OrdinalIgnoreCase)) { Tabs.SelectedItem = tab; return; }
    }

    private void Save(Action<AppSettings> change)
    {
        if (_loading) return;
        var next = _settings.Current.Copy();
        next.KeyBindings = new Dictionary<string, string>(_settings.Current.KeyBindings, StringComparer.OrdinalIgnoreCase);
        change(next);
        _settings.Save(next);
    }

    // ─────────────────────────── Fill in ───────────────────────────

    private void Fill()
    {
        var s = _settings.Current;
        _loading = true;

        if (FontBox.Items.Count == 0)
            foreach (var name in Fonts.SystemFontFamilies.Select(f => f.Source).Append("Cascadia Mono").Distinct()
                         .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase))
                FontBox.Items.Add(name);
        // What's imported from VS Code may be a list («Fira Code, Consolas»): shown as is, at the very top.
        var font = s.EditorFont ?? Loc.T("Cascadia Mono");
        if (!FontBox.Items.Contains(font)) FontBox.Items.Insert(0, font);
        FontBox.SelectedItem = font;
        SizeSlider.Value = s.EditorFontSize ?? 14;
        SizeText.Text = $"{SizeSlider.Value:0} px";

        if (TabBox.Items.Count == 0) foreach (var n in new[] { 2, 4, 8 }) TabBox.Items.Add(n);
        if (!TabBox.Items.Contains(s.TabSize)) TabBox.Items.Add(s.TabSize);
        TabBox.SelectedItem = s.TabSize;
        SpacesCheck.IsChecked = s.InsertSpaces;
        WrapCheck.IsChecked = s.WordWrap;
        WhitespaceCheck.IsChecked = s.ShowWhitespace;
        LinesCheck.IsChecked = s.LineNumbers;
        GuidesCheck.IsChecked = s.IndentGuides;
        PreviewTabsCheck.IsChecked = s.PreviewTabs;
        VimCheck.IsChecked = s.VimMode;
        VimClipCheck.IsChecked = s.VimSystemClipboard;
        VimClipCheck.IsEnabled = s.VimMode;

        if (LanguageBox.Items.Count == 0)
            foreach (var (code, name) in Languages) LanguageBox.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        LanguageBox.SelectedItem = LanguageBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == s.Language)
                                   ?? LanguageBox.Items[0];

        NotifyCheck.IsChecked = s.SystemNotifications;
        BrowserCheck.IsChecked = s.BrowserAutoOpen;
        TasksCheck.IsChecked = s.AutoCompleteTasks;

        FillShells();
        FillKeys();
        FillImport();
        _loading = false;
    }

    /// <summary>The languages, each with its name in its own language (so someone who doesn't understand the current one can find it).</summary>
    private static readonly (string? Code, string Name)[] Languages =
    [
        (null, Loc.T("Automatic (Windows language)")),
        ("es", "Español"),
        ("en", "English"),
    ];

    private void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageBox.SelectedItem is not ComboBoxItem { Tag: var tag }) return;
        var code = tag as string;
        Save(s => s.Language = code);
        try { System.IO.File.Delete(AppPaths.In(Loc.InstallerChoiceFile)); } catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { }
        // The language is chosen at startup: it says in both languages that a reopen is needed, in case you just switched to one you understand.
        LanguageHint.Text = Loc.Resolve(code) == Loc.Language
            ? Loc.T("Applies when you open BooSight again.")
            : Loc.Resolve(code) == "en" ? "Close and open BooSight again to see it in English." : "Cierra BooSight y vuelve a abrirla para verla en español.";
    }

    private void FillShells()
    {
        ShellList.Children.Clear();
        var now = Habits.ShellFor(_settings.Current.TerminalShell);
        foreach (var sh in Habits.Shells())
        {
            var shell = sh;
            var radio = new RadioButton
            {
                Content = shell.Name, GroupName = "shell", IsChecked = shell.Id == now.Id,
                Margin = new Thickness(0, 0, 0, 12), ToolTip = shell.Exe, VerticalContentAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
            };
            radio.SetResourceReference(ForegroundProperty, "Text"); // follows the theme if you change it right here
            radio.Checked += (_, _) => Save(x => x.TerminalShell = shell.Id);
            ShellList.Children.Add(radio);
        }
        ShellList.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Hint"),
            Text = Loc.T("Only the ones you have installed show up. Used in new terminals; open ones stay as they were."),
        });
    }

    private void FillKeys()
    {
        KeyCommand.ItemsSource = _commands;
        KeyCommand.DisplayMemberPath = nameof(CommandCatalog.Item.Title);
        KeyCapture.Text = Loc.T("Click here and press the combination");

        KeyList.Children.Clear();
        var bindings = _settings.Current.KeyBindings.OrderBy(kv => kv.Key).ToList();
        NoKeys.Visibility = bindings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (gesture, id) in bindings)
        {
            var key = gesture;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var remove = new Button { Content = Loc.T("Remove"), Style = (Style)FindResource("GhostButton"), Margin = new Thickness(12, 0, 0, 0) };
            remove.Click += (_, _) => { Save(x => x.KeyBindings.Remove(key)); FillKeys(); };
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var keyText = new TextBlock { Text = Keymap.Pretty(key), FontWeight = FontWeights.Bold, Width = 180, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(keyText, Dock.Left);
            row.Children.Add(keyText);
            row.Children.Add(new TextBlock
            {
                Text = _commands.FirstOrDefault(c => c.Id == id)?.Title ?? id,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            KeyList.Children.Add(row);
        }
    }

    private void FillImport()
    {
        // Without naming editors: import from the one you used last (Find sorts them that way).
        var source = VsCodeImport.Find().FirstOrDefault();
        ImportButton.Tag = source;
        ImportButton.IsEnabled = source is not null;
        if (source is null) ImportText.Text = Loc.T("I didn't find settings from another editor on this computer.");
    }

    // ─────────────────────────── Changes ───────────────────────────

    private void Font_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (FontBox.SelectedItem is not string text) return;
        if (text == (_settings.Current.EditorFont ?? Loc.T("Cascadia Mono"))) return;
        Save(x => x.EditorFont = text == "Cascadia Mono" ? null : text);
    }

    private void Size_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SizeText is null) return;
        SizeText.Text = $"{e.NewValue:0} px";
        // Saved on release (300 ms without moving): dragging saved the settings at every step and repainted every editor.
        _sizeValue = e.NewValue;
        _sizeTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _sizeTimer.Tick -= SizeTimer_Tick;
        _sizeTimer.Tick += SizeTimer_Tick;
        _sizeTimer.Stop();
        _sizeTimer.Start();
    }

    private System.Windows.Threading.DispatcherTimer? _sizeTimer;
    private double _sizeValue;

    private void SizeTimer_Tick(object? sender, EventArgs e)
    {
        _sizeTimer?.Stop();
        var v = _sizeValue;
        Save(x => x.EditorFontSize = v);
    }

    private void Tab_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (TabBox.SelectedItem is int n) Save(x => x.TabSize = n);
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box) return;
        bool on = box.IsChecked == true;
        switch (box.Tag as string)
        {
            case "spaces": Save(x => x.InsertSpaces = on); break;
            case "wrap": Save(x => x.WordWrap = on); break;
            case "whitespace": Save(x => x.ShowWhitespace = on); break;
            case "lines": Save(x => x.LineNumbers = on); break;
            case "guides": Save(x => x.IndentGuides = on); break;
            case "previewtabs": Save(x => x.PreviewTabs = on); break;
            case "vim": Save(x => x.VimMode = on); VimClipCheck.IsEnabled = on; break;
            case "vimclip": Save(x => x.VimSystemClipboard = on); break;
            case "notify": Save(x => x.SystemNotifications = on); break;
            case "browser": Save(x => x.BrowserAutoOpen = on); break;
            case "tasks": Save(x => x.AutoCompleteTasks = on); break;
        }
    }

    // ─────────────────────────── Shortcuts ───────────────────────────

    private string? _captured;

    private void KeyCapture_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var gesture = Keymap.Gesture(key, Keyboard.Modifiers);
        if (gesture is null or "tab" or "shift+tab") return; // Tab keeps moving focus
        e.Handled = true;
        if (gesture == "escape") { _captured = null; KeyCapture.Text = ""; return; }
        _captured = gesture;
        var mine = _settings.Current.KeyBindings.TryGetValue(gesture, out var id) ? _commands.FirstOrDefault(c => c.Id == id)?.Title ?? id : null;
        KeyCapture.Text = Keymap.Pretty(gesture) + (mine is null ? "" : Loc.F("   (currently: {0})", mine));
    }

    private void AddKey_Click(object sender, RoutedEventArgs e)
    {
        if (_captured is null) { KeyCapture.Focus(); KeyCapture.Text = Loc.T("Click here and press the combination"); return; }
        if (KeyCommand.SelectedItem is not CommandCatalog.Item cmd) { KeyCommand.IsDropDownOpen = true; return; }
        var gesture = _captured;
        Save(x => x.KeyBindings[gesture] = cmd.Id);
        _captured = null;
        KeyCapture.Text = "";
        KeyCommand.SelectedItem = null;
        FillKeys();
    }

    // ─────────────────────────── Import ───────────────────────────

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (ImportButton.Tag is VsCodeImport.Source source) Import(source);
    }

    private void Import(VsCodeImport.Source source)
    {
        var (next, done, skipped) = VsCodeImport.Apply(source, _settings.Current);
        var extra = Views.BooDialog.Stack(
            done.Count > 0 ? Views.BooDialog.Bullets(done, Loc.T("Will be imported"), "✓", "Ok") : null,
            skipped.Count > 0 ? Views.BooDialog.Bullets(skipped, Loc.T("Won't be imported"), "–", "TextFaint") : null);
        if (done.Count == 0)
        {
            BooDialog.Info(this, Loc.T("No settings to import"), skipped.Count > 0 ? Loc.T("None of it can be used in BooSight.") : Loc.T("There was nothing to bring over."), skipped.Count > 0 ? extra : null);
            return;
        }
        if (!BooDialog.Confirm(this, Loc.T("Apply these settings?"), Loc.T("You can change each one right here afterwards."), Loc.T("Apply"), extra: extra)) return;
        bool themeChanged = next.Theme != _settings.Current.Theme;
        _settings.Save(next);
        if (themeChanged && next.Theme is { } theme) Themes.ThemeManager.Choose(theme);
        Fill();
    }
}
