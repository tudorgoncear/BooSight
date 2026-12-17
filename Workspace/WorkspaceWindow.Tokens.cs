using System.Windows;
using System.Windows.Threading;
using Boo.Ai;
using Boo.Services;

namespace Boo.Workspace;

/// <summary>
/// The context of this project's Claude Code session, always visible in the editor bar («Context 34%»).
/// Past 50% it warns once per session: save the handoff and run /clear. Click: the usage panel.
/// </summary>
public partial class WorkspaceWindow
{
    private readonly DispatcherTimer _tokensTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly HashSet<string> _warnedSessions = [];
    private bool _tokensBusy;

    private void InitTokens()
    {
        _tokensTimer.Tick += async (_, _) => await RefreshContextChipAsync();
        _tokensTimer.Start();
        Closed += (_, _) => _tokensTimer.Stop();
        _ = RefreshContextChipAsync();
    }

    private async Task RefreshContextChipAsync()
    {
        if (_tokensBusy || WindowState == WindowState.Minimized) return;
        _tokensBusy = true;
        try
        {
            var root = _vm.Root;
            var s = await Task.Run(() => ClaudeSessions.Current(root));
            // A session from hours ago isn't «the current one»: not shown.
            if (s is null || DateTime.Now - s.LastActivity > TimeSpan.FromHours(6))
            {
                ContextChip.Visibility = Visibility.Collapsed;
                return;
            }
            ContextChip.Visibility = Visibility.Visible;
            ContextChipText.Text = Loc.F("Context {0:0}%", s.Percent);
            ContextChipText.Foreground = (System.Windows.Media.Brush)FindResource(
                s.Percent >= 75 ? "Err" : s.Percent >= Views.TokensWindow.AdvicePercent ? "AccentText" : "TextFaint");
            ContextChip.ToolTip = Loc.F("Claude Code session: {0} of {1} tokens. Click: what's using them.", Views.TokensWindow.Tk(s.ContextTokens), Views.TokensWindow.Tk(s.ContextWindow));

            if (s.Percent >= Views.TokensWindow.AdvicePercent && _warnedSessions.Add(s.Id))
                Troubles.Report(new Trouble("context:" + _vm.ProjectName,
                    Loc.F("The Claude Code session for {0} is at {1:0}% of its context: save the handoff and run /clear.", _vm.ProjectName, s.Percent),
                    Loc.T("See what's using it"), _ => { OpenTokens(); return Task.FromResult<string?>(null); })
                {
                    IsInfo = true,
                    AltLabel = Loc.T("See the handoff"),
                    Alt = () => Views.HandoffWindow.Open(this, _vm.ProjectName),
                });
        }
        catch (Exception ex) { BooLog.Error("session context", ex); }
        finally { _tokensBusy = false; }
    }

    private void OpenTokens() => Views.TokensWindow.Open(this, _vm.Root);

    private void ContextChip_Click(object sender, RoutedEventArgs e) => OpenTokens();

    private void MenuTokens_Click(object sender, RoutedEventArgs e) => OpenTokens();
}
