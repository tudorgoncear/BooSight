using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Boo.Workspace;

/// <summary>
/// «Share with AI» in the terminal panel: the visible terminal, read only or read and write (see <see cref="SharedTerminals"/>).
/// </summary>
public partial class WorkspaceWindow
{
    private void TerminalShare_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTerminal is not { Control: EasyWindowsTerminalControl.EasyTerminalControl } session || session.IsReadOnly) return;
        var menu = new ContextMenu { PlacementTarget = TerminalShareButton, Placement = PlacementMode.Bottom };
        void Add(string text, string tip, TerminalShare mode)
        {
            var item = new MenuItem { Header = text, ToolTip = tip, IsCheckable = true, IsChecked = session.Share == mode };
            item.Click += (_, _) => { SharedTerminals.SetShare(session, mode); ShowShareState(); };
            menu.Items.Add(item);
        }
        Add(Loc.T("Don't share"), Loc.T("The AI can't see or use this terminal"), TerminalShare.None);
        Add(Loc.T("Read only"), Loc.T("The AI reads what comes out from now on; it can't type"), TerminalShare.Read);
        Add(Loc.T("Read and write"), Loc.T("The AI can also propose commands: you see each one and accept it or reject it before it's sent"), TerminalShare.Write);
        menu.Items.Add(new Separator());
        var log = new MenuItem { Header = Loc.T("Commands the AI has sent…") };
        log.Click += (_, _) => OpenAuditLog();
        menu.Items.Add(log);
        menu.IsOpen = true;
    }

    /// <summary>The button says how the visible terminal is shared.</summary>
    private void ShowShareState()
    {
        if (_activeTerminal is not { } s) return;
        TerminalShareButton.Content = s.Share switch
        {
            TerminalShare.Read => Loc.T("Shared: read"),
            TerminalShare.Write => Loc.T("Shared: read and write"),
            _ => Loc.T("Share with AI"),
        };
    }

    private void OpenAuditLog()
    {
        var path = SharedTerminals.AuditPath;
        if (!System.IO.File.Exists(path))
        {
            Views.BooDialog.Info(this, Loc.T("The AI hasn't sent any commands yet"),
                Loc.T("Every command the AI sends to a shared terminal is recorded here, with the time, whether you accepted it and what came out."));
            return;
        }
        OpenFileAt(path, int.MaxValue); // the latest, at the end
    }

#if DEBUG
    /// <summary>For Services/DevHook: «terminal-share read|write|none» on the visible terminal.</summary>
    internal string DevTerminalShare(string arg)
    {
        if (_activeTerminal is not { } s) return "no terminal";
        SharedTerminals.SetShare(s, arg switch { "read" => TerminalShare.Read, "write" or "write-approved" => TerminalShare.Write, _ => TerminalShare.None });
        if (arg == "write-approved") s.ApproveAllUntil = DateTime.Now.AddMinutes(1); // to test without the dialog
        ShowShareState();
        return $"{s.Id} {s.Share}";
    }
#endif
}
