namespace Boo.Services;

/// <summary>
/// The palette commands that can be given a shortcut, with their names. They live here (and not only in the project
/// window) so shortcuts can be chosen in Settings without any project open.
/// </summary>
public static class CommandCatalog
{
    public sealed record Item(string Id, string Title, string Group);

    public static readonly IReadOnlyList<Item> All =
    [
        new("boo.palette", Loc.T("Command palette"), Loc.T("View")),
        new("boo.approve", Loc.T("Approve the pending permission"), Loc.T("AI")),
        new("boo.approveAlways", Loc.T("Always approve this permission"), Loc.T("AI")),
        new("boo.deny", Loc.T("Deny the pending permission"), Loc.T("AI")),
        new("boo.undoAi", Loc.T("Undo the AI's last change"), Loc.T("AI")),
        new("boo.redoAi", Loc.T("Redo what you undid"), Loc.T("AI")),
        new("boo.lastChange", Loc.T("Go to the AI's last change"), Loc.T("AI")),
        new("boo.stop", Loc.T("Stop the AI"), Loc.T("AI")),
        new("boo.newChat", Loc.T("New conversation"), Loc.T("AI")),
        new("boo.focusChat", Loc.T("Write to the AI"), Loc.T("AI")),
        new("boo.why", Loc.T("Why is this line like this?"), Loc.T("AI")),
        new("boo.askLine", Loc.T("Ask the AI about this line"), Loc.T("AI")),
        new("boo.attach", Loc.T("Attach an image to the message"), Loc.T("AI")),
        new("boo.architecture", Loc.T("See the project's architecture"), Loc.T("AI")),
        new("boo.focus", Loc.T("Focus mode"), Loc.T("AI")),
        new("boo.phone", Loc.T("See it on your phone"), Loc.T("View")),
        new("boo.browser", Loc.T("Open the browser"), Loc.T("View")),
        new("boo.openUrl", Loc.T("Open an address in the browser"), Loc.T("View")),
        new("boo.terminal", Loc.T("Open or fold the terminal"), Loc.T("View")),
        new("boo.newTerminal", Loc.T("New terminal"), Loc.T("View")),
        new("boo.tasks", Loc.T("Tasks and TODOs in the code"), Loc.T("View")),
        new("boo.tools", Loc.T("Project tools"), Loc.T("View")),
        new("boo.changes", Loc.T("See this file's changes"), Loc.T("View")),
        new("boo.mdPreview", Loc.T("Markdown: preview or text"), Loc.T("View")),
        new("boo.themes", Loc.T("Change theme"), Loc.T("View")),
        new("boo.find", Loc.T("Find in this file"), Loc.T("Search")),
        new("boo.searchProject", Loc.T("Search the whole project"), Loc.T("Search")),
        new("boo.findFile", Loc.T("Find a file"), Loc.T("File")),
        new("boo.openEditors", Loc.T("Open files"), Loc.T("File")),
        new("boo.save", Loc.T("Save"), Loc.T("File")),
        new("boo.saveAll", Loc.T("Save all"), Loc.T("File")),
        new("boo.closeTab", Loc.T("Close tab"), Loc.T("File")),
        new("boo.navBack", Loc.T("Go back to where you were (previous file)"), Loc.T("View")),
        new("boo.navForward", Loc.T("Go forward (history)"), Loc.T("View")),
        new("boo.viewLeft", Loc.T("View to the left (Tools ← code ← browser)"), Loc.T("View")),
        new("boo.viewRight", Loc.T("View to the right (Tools → code → browser)"), Loc.T("View")),
        new("boo.nextTab", Loc.T("Next tab"), Loc.T("File")),
        new("boo.prevTab", Loc.T("Previous tab"), Loc.T("File")),
        new("boo.closeOthers", Loc.T("Close the other tabs"), Loc.T("File")),
        new("boo.closeSaved", Loc.T("Close saved tabs"), Loc.T("File")),
        new("boo.closeAll", Loc.T("Close all tabs"), Loc.T("File")),
        new("boo.reopenTab", Loc.T("Reopen closed tab"), Loc.T("File")),
        new("boo.keepOpen", Loc.T("Keep the tab open"), Loc.T("File")),
        new("boo.pinTab", Loc.T("Pin or unpin the tab"), Loc.T("File")),
        new("boo.openProject", Loc.T("Open another project"), Loc.T("File")),
        new("boo.reloadTree", Loc.T("Reload the file tree"), Loc.T("File")),
        new("boo.vim", Loc.T("Vim mode: turn on or off"), Loc.T("Editor")),
        new("boo.wrap", Loc.T("Word wrap: turn on or off"), Loc.T("Editor")),
        new("boo.whitespace", Loc.T("Show or hide spaces and tabs"), Loc.T("Editor")),
        new("boo.indentGuides", Loc.T("Show or hide indent guides"), Loc.T("Editor")),
        new("boo.fontBigger", Loc.T("Bigger editor font"), Loc.T("Editor")),
        new("boo.fontSmaller", Loc.T("Smaller editor font"), Loc.T("Editor")),
        new("boo.goLine", Loc.T("Go to line"), Loc.T("Editor")),
        new("boo.marksSeen", Loc.T("Seen: clear the AI's marks"), Loc.T("Editor")),
        new("boo.rules", Loc.T("AI rules"), Loc.T("Settings")),
        new("boo.handoff", Loc.T("Session handoff"), Loc.T("AI")),
        new("boo.tokens", Loc.T("Token usage"), Loc.T("AI")),
        new("boo.git.status", Loc.T("Git: what changed (git status)"), Loc.T("Git")),
        new("boo.git.log", Loc.T("Git: latest commits (git log)"), Loc.T("Git")),
        new("boo.git.diff", Loc.T("Git: uncommitted differences (git diff)"), Loc.T("Git")),
    ];
}
