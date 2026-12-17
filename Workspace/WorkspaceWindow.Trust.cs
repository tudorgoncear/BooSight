namespace Boo.Workspace;

/// <summary>Restricted mode: the question when opening a folder you haven't trusted, and turning things on after trusting it.</summary>
public partial class WorkspaceWindow
{
    private void InitTrust()
    {
        _vm.TrustGranted += InitGit;
        Closed += (_, _) => _vm.TrustGranted -= InitGit;
        if (!_vm.IsRestricted) return;
        ContentRendered += AskTrust;
    }

    private void AskTrust(object? sender, EventArgs e)
    {
        ContentRendered -= AskTrust;
        if (!_vm.IsRestricted) return;
        var answer = Views.BooDialog.Show(this, Views.DialogTone.Warning, Loc.T("Do you trust the authors of this folder?"),
            Loc.F("Opening a project can run its code: the language servers build it, and Git and the formatters follow the project's own settings and tools.\n\nIf you downloaded {0} from someone you don't know, keep restricted mode: you can read and edit it, and nothing of it runs on its own. You can trust it later from the notice bar.", _vm.ProjectName),
            [new(Loc.T("Keep restricted mode"), 0), new(Loc.T("I trust it"), 1, Views.DialogButtonKind.Primary)], cancelResult: 0);
        if (answer == 1) _vm.TrustFolder();
    }
}
