using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Boo.Ai;
using Boo.Services;

namespace Boo.Views;

/// <summary>Add and edit terminal agents. Works on a copy and only saves when Save is clicked.</summary>
public partial class CliAgentsWindow : Window
{
    private readonly SettingsStore _settings;
    private readonly ObservableCollection<CliAgent> _rows;
    private bool _loading;

    public CliAgentsWindow(SettingsStore settings)
    {
        InitializeComponent();
        _settings = settings;
        _rows = new(settings.Current.CliAgents.Select(CliAgentPresets.Clone));
        List.ItemsSource = _rows;
        void SyncEmpty() => ListEmpty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _rows.CollectionChanged += (_, _) => SyncEmpty();
        SyncEmpty();

        foreach (var preset in CliAgentPresets.All)
        {
            var p = preset;
            bool installed = p.Command.Length > 0 && GenericCliProvider.Resolve(p.Command) is not null;
            var b = new Button
            {
                Content = installed ? $"{p.Name} ✓" : p.Name,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
                ToolTip = p.Command.Length == 0 ? Loc.T("An agent that isn't on the list")
                    : installed ? Loc.F("Installed: {0}", p.Command)
                    : Loc.T("It isn't on your PC yet.") + " " + (CliAgentPresets.InstallHint(p.Command) ?? Loc.T("Install it before using it.")),
            };
            b.Click += (_, _) =>
            {
                var row = CliAgentPresets.Clone(p);
                _rows.Add(row);
                List.SelectedItem = row;
                var target = p.Command.Length == 0 ? NameBox : ArgsBox;
                Dispatcher.BeginInvoke(() => target.Focus(), System.Windows.Threading.DispatcherPriority.Input);
            };
            Presets.Children.Add(b);
        }

        // Opens on «Agents on your PC»: installing and signing in is the first thing needed.
        RefreshKnown();
    }

    private CliAgent? Current => List.SelectedItem as CliAgent;

    // ───────────── Agents on your PC: install and sign in ─────────────

    public enum StatusKind { None, Ok, Warn }

    public sealed record KnownRow(KnownAgent Agent, string StatusText, StatusKind Kind,
        bool CanInstall, string InstallLabel, string? InstallTooltip, bool CanLogin)
    {
        /// <summary>Already signed in, the button is secondary: it's only for switching accounts.</summary>
        public bool CanRelogin => CanLogin && Kind == StatusKind.Ok && AgentInstaller.IsLoggedIn(Agent) == true;
        public bool ShowLogin => CanLogin && !CanRelogin;
    }

    private bool _busy;

    private void RefreshKnown()
    {
        Known.ItemsSource = AgentInstaller.All.Select(a =>
        {
            var path = AgentInstaller.Locate(a);
            var logged = AgentInstaller.IsLoggedIn(a);
            bool editorCopy = a.Command == "claude" && AgentInstaller.IsEditorCopy(path);

            if (path is null)
                return new KnownRow(a,
                    a.NpmPackage is not null && !AgentInstaller.HasNpm ? Loc.T("Not installed. Node.js, which it needs, will be installed too.") : Loc.T("Not installed."),
                    StatusKind.None, true, Loc.T("Install"), Loc.F("Runs: {0}", AgentInstaller.InstallScript(a)), false);

            if (editorCopy)
                return new KnownRow(a,
                    Loc.T("It works with the copy from an editor extension. Install it separately so you don't depend on it."),
                    StatusKind.Warn, true, Loc.T("Install separately"), Loc.F("Runs: {0}", AgentInstaller.InstallScript(a)), true);

            return logged switch
            {
                true => new KnownRow(a, Loc.T("Installed and signed in. It already shows up in the AI picker."), StatusKind.Ok, false, "", null, true),
                false => new KnownRow(a, Loc.T("Installed. You still need to sign in."), StatusKind.Warn, false, "", null, true),
                null => new KnownRow(a, Loc.T("Installed. If you haven't signed in, do it here."), StatusKind.Ok, false, "", null, true),
            };
        }).ToList();
    }

    private void ShowKnown_Click(object sender, RoutedEventArgs e)
    {
        List.SelectedItem = null;
        RefreshKnown();
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || (sender as FrameworkElement)?.Tag is not KnownRow row) return;
        var a = row.Agent;
        await RunAsync($"Instalar {a.Name}", AgentInstaller.InstallScript(a),
            waitingText: Loc.F("Installing {0} in the window that just opened…", a.Name),
            succeeded: () => AgentInstaller.Locate(a) is { } p && !(a.Command == "claude" && AgentInstaller.IsEditorCopy(p)),
            successText: Loc.F("{0} installed! You can close the terminal window now (Enter).", a.Name));
    }

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || (sender as FrameworkElement)?.Tag is not KnownRow row) return;
        var a = row.Agent;
        var before = AgentInstaller.CredentialsWrittenAt(a);
        await RunAsync(Loc.F("Sign in to {0}", a.Name), AgentInstaller.LoginScript(a),
            waitingText: Loc.F("Sign in to {0} in the window that just opened (and in the browser if it opens)…", a.Name),
            // Detects the sign-in as soon as the agent saves its credentials, without waiting for you to close the window.
            succeeded: () => AgentInstaller.CredentialsWrittenAt(a) is { } t && (before is null || t > before),
            successText: Loc.F("Signed in to {0}! You can close the terminal window now (Enter).", a.Name));
    }

    private async Task RunAsync(string title, string script, string waitingText, Func<bool> succeeded, string successText)
    {
        _busy = true;
        SetStatus(waitingText, "AccentText");

        bool done = false;
        var poll = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        poll.Tick += (_, _) =>
        {
            if (done || !succeeded()) return;
            done = true;
            SetStatus(successText, "Ok");
            RefreshKnown();
        };
        poll.Start();

        try
        {
            await AgentInstaller.RunInTerminalAsync(title, script);
            if (!done && succeeded()) { done = true; SetStatus(successText.Replace(Loc.T(" You can close the terminal window now (Enter)."), ""), "Ok"); }
            else if (!done) SetStatus(Loc.T("The window closed. If it went well, it already shows up in the AI picker; if not, check the status below."), "TextDim");
        }
        catch (Exception ex)
        {
            SetStatus(Loc.F("Couldn't open the terminal: {0}.", Services.Doctor.Why(ex)), "Err");
        }
        finally
        {
            poll.Stop();
            _busy = false;
            RefreshKnown();
        }
    }

    private void SetStatus(string text, string brushKey)
    {
        Status.Text = text;
        Status.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _loading = true;
        var r = Current;
        FormScroll.Visibility = r is null ? Visibility.Collapsed : Visibility.Visible;
        FormEmpty.Visibility = r is null ? Visibility.Visible : Visibility.Collapsed;
        NameBox.Text = r?.Name ?? "";
        CommandBox.Text = r?.Command ?? "";
        ArgsBox.Text = r?.Arguments ?? "";
        ModelFlagBox.Text = r is null ? "" : GenericCliProvider.ModelFlagFor(r);
        ModelsBox.Text = r?.Models ?? "";
        EditBox.Text = r?.EditArgs ?? "";
        ReadOnlyBox.Text = r?.ReadOnlyArgs ?? "";
        FullBox.Text = r?.FullArgs ?? "";
        TestOutput.Visibility = Visibility.Collapsed;
        UpdateCommandHint();
        _loading = false;
    }

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        if (_loading || Current is not { } r) return;
        r.Name = NameBox.Text.Trim();
        r.Command = CommandBox.Text.Trim();
        r.Arguments = ArgsBox.Text.Trim();
        if (ReferenceEquals(sender, ModelFlagBox)) r.ModelFlag = ModelFlagBox.Text.Trim();
        r.Models = ModelsBox.Text.Trim();
        r.EditArgs = EditBox.Text.Trim();
        r.ReadOnlyArgs = ReadOnlyBox.Text.Trim();
        r.FullArgs = FullBox.Text.Trim();
        if (r.ModelFlag is null && (ReferenceEquals(sender, CommandBox) || ReferenceEquals(sender, ArgsBox)))
        {
            _loading = true;
            ModelFlagBox.Text = GenericCliProvider.ModelFlagFor(r);
            _loading = false;
        }
        if (ReferenceEquals(sender, CommandBox)) UpdateCommandHint();
        List.Items.Refresh();
    }

    private void UpdateCommandHint()
    {
        var cmd = CommandBox.Text.Trim();
        CommandHint.Text = cmd.Length == 0 ? Loc.T("The agent's executable: its name if it's on the PATH, or the full path.")
            : GenericCliProvider.Resolve(cmd) is { } path ? Loc.F("Found: {0}", path)
            : Loc.F("Can't find «{0}» on your PC.", cmd) + " " + (CliAgentPresets.InstallHint(cmd) ?? Loc.T("Install it or type the full path to the executable."));
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (GenericCliProvider.Resolve(CommandBox.Text) is not { } exe)
        {
            ShowTest(Loc.F("Can't find “{0}”.", CommandBox.Text.Trim()), error: true);
            return;
        }

        ShowTest(Loc.T("Testing…"), error: false);
        Process? started = null;
        try
        {
            using var proc = started = new Process
            {
                StartInfo = new ProcessStartInfo(exe, "--version")
                {
                    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                },
            };
            proc.Start();
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await proc.WaitForExitAsync(cts.Token);
            var text = ((await outTask) + (await errTask)).Trim();
            ShowTest(text.Length == 0 ? Loc.F("Responds (code {0}).", proc.ExitCode) : text.Split('\n')[0].Trim(), error: proc.ExitCode != 0);
        }
        catch (OperationCanceledException)
        {
            try { started?.Kill(entireProcessTree: true); } catch { /* ya terminó */ }
            ShowTest(Loc.T("No answer in 15 s (maybe it doesn't support --version)."), error: true);
        }
        catch (Exception ex) { ShowTest(ex.Message, error: true); }
    }

    private void ShowTest(string text, bool error)
    {
        TestOutput.Text = text;
        TestOutput.SetResourceReference(TextBlock.ForegroundProperty, error ? "Err" : "Ok"); // follows the theme live
        TestOutput.Visibility = Visibility.Visible;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } r) _rows.Remove(r);
        if (_rows.Count > 0) List.SelectedIndex = 0;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            var flag = GenericCliProvider.ModelFlagFor(row);
            var ids = row.Models.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if ((flag.Length == 0 || System.Text.RegularExpressions.Regex.IsMatch(flag, @"\A--?[a-zA-Z0-9][a-zA-Z0-9_-]*\z"))
                && ids.All(GenericCliProvider.ValidModel)) continue;
            List.SelectedItem = row;
            Status.Text = Loc.T("Check the model parameter and the comma-separated identifiers.");
            Status.SetResourceReference(TextBlock.ForegroundProperty, "Err");
            return;
        }
        var bad = _rows.FirstOrDefault(r => r.Name.Length == 0 || r.Command.Length == 0);
        if (bad is not null)
        {
            List.SelectedItem = bad;
            Status.Text = Loc.T("This agent is missing its name or command. Fill it in and save again.");
            Status.SetResourceReference(TextBlock.ForegroundProperty, "Err"); // follows the theme live
            return;
        }

        var s = _settings.Current.Copy();
        s.CliAgents = _rows.Select(CliAgentPresets.Clone).ToList();
        _settings.Save(s);
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
