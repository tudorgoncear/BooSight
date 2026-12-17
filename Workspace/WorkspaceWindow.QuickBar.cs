using System.Windows;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// The buttons next to the menu: undo, redo, save the file you're in and save all. They act on the
/// editor with focus (the main one or a side one). They're disabled when there's nothing to do.
/// </summary>
public partial class WorkspaceWindow
{
    private DispatcherTimer? _quickBarTimer;

    private void InitQuickBar()
    {
        // What changes their state (typing, undo, save, switching tab or editor) is a lot and varied:
        // it's checked every so often while the window is active. It's very cheap.
        _quickBarTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(300) };
        _quickBarTimer.Tick += (_, _) => UpdateQuickBar();
        Activated += (_, _) => { UpdateQuickBar(); _quickBarTimer.Start(); };
        Deactivated += (_, _) => _quickBarTimer.Stop();
        Closed += (_, _) => _quickBarTimer.Stop();
        UpdateQuickBar();
    }

    /// <summary>The document of the editor you're in (null if it's a diff or there's none).</summary>
    private EditorDocument? QuickDoc()
    {
        var (_, _, path) = CodeTarget();
        if (path is null) return null;
        return _vm.Documents.FirstOrDefault(d => !d.IsDiff && string.Equals(d.FullPath, path, StringComparison.OrdinalIgnoreCase));
    }

    private void UpdateQuickBar()
    {
        if (UndoButton is null) return;
        var (ed, _, path) = CodeTarget();
        bool code = path is not null && ed.Document is not null && !ed.IsReadOnly;
        var doc = QuickDoc();
        int dirty = _vm.Documents.Count(d => !d.IsDiff && d.IsDirty);
        Set(UndoButton, code && ed.CanUndo, Loc.T("Undo (Ctrl+Z)"));
        Set(RedoButton, code && ed.CanRedo, Loc.T("Redo (Ctrl+Y)"));
        Set(SaveButton, doc is { IsDirty: true }, doc is { IsDirty: true } ? Loc.F("Save {0} (Ctrl+S)", System.IO.Path.GetFileName(doc.FullPath)) : Loc.T("Save (Ctrl+S): no unsaved changes"));
        Set(SaveAllButton, dirty > 0, dirty switch
        {
            0 => Loc.T("Save all (Ctrl+Shift+S): no unsaved changes"),
            1 => Loc.T("Save all: 1 file with changes (Ctrl+Shift+S)"),
            _ => Loc.F("Save all: {0} files with changes (Ctrl+Shift+S)", dirty),
        });

        static void Set(System.Windows.Controls.Button b, bool on, string tip)
        {
            if (b.IsEnabled != on) { b.IsEnabled = on; b.Opacity = on ? 1 : 0.35; }
            if (!Equals(b.ToolTip, tip)) b.ToolTip = tip;
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        var (ed, _, _) = CodeTarget();
        if (ed.CanUndo) ed.Undo();
        ed.Focus();
        UpdateQuickBar();
    }

    private void Redo_Click(object sender, RoutedEventArgs e)
    {
        var (ed, _, _) = CodeTarget();
        if (ed.CanRedo) ed.Redo();
        ed.Focus();
        UpdateQuickBar();
    }

    private void SaveFile_Click(object sender, RoutedEventArgs e)
    {
        var (ed, _, _) = CodeTarget();
        if (QuickDoc() is { IsDirty: true } doc) _vm.TrySave(doc);
        ed.Focus();
        UpdateQuickBar();
    }

    private void SaveAllFiles_Click(object sender, RoutedEventArgs e)
    {
        _vm.TrySaveAll();
        UpdateQuickBar();
    }
}
