using System.Windows;
using Boo.Services;
using Microsoft.Win32;

namespace Boo.ViewModels;

/// <summary>Shared UI flow for "Connect project…".</summary>
public static class ProjectConnectFlow
{
    public static void Run(SettingsStore settings)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("Choose the root folder of the project you want to connect to BooSight") };
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        if (dialog.ShowDialog(owner) != true) return;

        var folder = dialog.FolderName;
        var files = Views.BooDialog.Stack(
            Views.BooDialog.Well(Views.BooDialog.Bullets(
            [
                Loc.T("CLAUDE.md, AGENTS.md and GEMINI.md: instructions and rules for the AI"),
                Loc.T(".mcp.json: BooSight's server for Claude Code"),
                ".claude/settings.local.json · " + Loc.T("Approve the server and restore session context after /clear or compaction."),
                Loc.T(".gemini/settings.json: the server for Gemini CLI"),
            ], Loc.F("In {0}", folder))),
            Views.BooDialog.Note(Loc.T("If they already exist, only BooSight's block is added or updated; your content isn't touched.")));
        if (!Views.BooDialog.Confirm(owner, Loc.T("Connect this project to BooSight?"), Loc.T("These files are created or updated so your AI explains its decisions here."),
                Loc.T("Connect"), extra: files)) return;

        try
        {
            var changes = ProjectConnector.Connect(folder, settings.Current);
            settings.Current.LastProjectFolder = folder;
            settings.Save(settings.Current);
            if (Application.Current.MainWindow?.DataContext is MainViewModel main)
                main.Start.RefreshRecent();
            Views.BooDialog.Info(owner, Loc.T("Project connected"),
                Loc.T("Open your AI (Claude Code, Codex…) in that folder and start working: it will read CLAUDE.md or AGENTS.md and explain its decisions here."),
                Views.BooDialog.Stack(Views.BooDialog.Well(Views.BooDialog.Bullets(changes, Loc.T("Done"), "✓", "Ok")),
                    Views.BooDialog.Note(Loc.T("For Codex or Cursor, see “Connect the AI” in Setup."))),
                Views.DialogTone.Success, Loc.T("Great"));
        }
        catch (Exception ex)
        {
            Troubles.Report(Doctor.Failed(Loc.T("Couldn't connect the project"), ex));
        }
    }
}
