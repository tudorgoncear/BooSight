#if DEBUG
namespace Boo.Workspace;

/// <summary>For Services/DevHook (development only): type, save and inspect the editor as a person would.</summary>
public partial class WorkspaceWindow
{
    /// <summary>Types at the end of the document, through the editor's own text input (as if from the keyboard). «\n» = Enter.</summary>
    internal string DevType(string text)
    {
        Activate();
        if (Editor.Document is null) return "no document";
        Editor.CaretOffset = Editor.Document.TextLength;
        var parts = text.Replace("\\n", "\n").Split('\n');
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0) Editor.TextArea.PerformTextInput(parts[i]);
            if (i < parts.Length - 1) Editor.TextArea.PerformTextInput("\n");
        }
        return DevDocState();
    }

    internal string DevSave()
    {
        _vm.SaveCommand.Execute(null);
        return DevDocState();
    }

    /// <summary>What Tools › «Architecture decisions» does: writes the ADRs of this project (and turns them on).</summary>
    internal string DevAdr()
    {
        var all = _vm.Store.Items.ToList();
        return string.Join(" | ", _vm.NamedRoots.Select(p => Services.AdrWriter.Write(p.Root, p.Name, all)).Select(r => $"{r.Count} → {r.Index}"));
    }

    /// <summary>The active document: path, unsaved or not, the open tabs and its last line.</summary>
    internal string DevDocState()
    {
        var d = _vm.ActiveDocument;
        if (d is null) return "no active document";
        var last = d.Document.Lines.Count > 0 ? d.Document.GetText(d.Document.Lines[^1]) : "";
        if (last.Length == 0 && d.Document.LineCount > 1) last = d.Document.GetText(d.Document.Lines[^2]);
        return $"{System.IO.Path.GetFileName(d.FullPath)} dirty={d.IsDirty} lines={d.Document.LineCount} last=«{last}» tabs=[{string.Join(", ", _vm.Documents.Select(x => x.Title + (x.IsDirty ? "*" : "")))}]";
    }
}
#endif
