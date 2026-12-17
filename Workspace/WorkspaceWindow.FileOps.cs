using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// Create files and folders and rename them in the tree itself, like in VS Code: a field appears where the name was,
/// Enter confirms, Esc leaves it as it was. From the «Files» header, right click or F2.
/// </summary>
public partial class WorkspaceWindow
{
    /// <summary>The name being typed (new or renaming) and where it is, to remove it when done.</summary>
    private FileNode? _editingNode;
    private ObservableCollection<FileNode>? _editingIn;

    /// <summary>The folder where it's created: the item's (if it's a file, its own) or the project root.</summary>
    private string TargetFolder(FileNode? node) =>
        node is null ? _vm.Root : node.IsDirectory ? node.FullPath : Path.GetDirectoryName(node.FullPath) ?? _vm.Root;

    private void TreeNewFile_Click(object sender, RoutedEventArgs e) => StartNew(TargetFolder(NodeOf(sender)), directory: false);
    private void TreeNewFolder_Click(object sender, RoutedEventArgs e) => StartNew(TargetFolder(NodeOf(sender)), directory: true);
    private void HeaderNewFile_Click(object sender, RoutedEventArgs e) => StartNew(TargetFolder(FileTree.SelectedItem as FileNode), directory: false);
    private void HeaderNewFolder_Click(object sender, RoutedEventArgs e) => StartNew(TargetFolder(FileTree.SelectedItem as FileNode), directory: true);
    private void TreeRename_Click(object sender, RoutedEventArgs e) { if (NodeOf(sender) is { } n) StartRename(n); }

    /// <summary>A slot with the name field, at the very top of that folder (which expands if it was collapsed).</summary>
    private void StartNew(string folder, bool directory)
    {
        CancelEdit();
        if (!string.IsNullOrEmpty(TreeSearchBox.Text)) TreeSearchBox.Text = ""; // with the search active, the tree isn't the real one
        var parent = FindNode(_vm.Tree, folder);
        ObservableCollection<FileNode> list;
        if (parent is null) list = _vm.Tree;
        else
        {
            parent.IsExpanded = true;
            list = parent.Children;
        }
        var pending = FileNode.Pending(folder, directory);
        // New file: with the project's extension already typed (.cs in a C# one…); the name is typed in front.
        if (!directory && Services.FileTemplates.SuggestExtension(folder, _vm.RootOf(Path.Combine(folder, "x")) ?? _vm.Root) is { } ext)
        {
            pending.SuggestedExt = ext;
            pending.EditText = ext;
        }
        // New folders, with the folders; new files, below the folders.
        int at = directory ? 0 : list.TakeWhile(n => n.IsDirectory).Count();
        list.Insert(at, pending);
        _editingNode = pending;
        _editingIn = list;
    }

    private void StartRename(FileNode node)
    {
        if (!node.CanRename) return;
        CancelEdit();
        node.EditText = node.Name;
        node.EditError = null;
        node.IsEditing = true;
        _editingNode = node;
        _editingIn = null;
    }

    private static FileNode? FindNode(IEnumerable<FileNode> level, string path)
    {
        foreach (var n in level)
        {
            if (string.IsNullOrEmpty(n.FullPath) || n.IsPending) continue;
            if (string.Equals(n.FullPath, path, StringComparison.OrdinalIgnoreCase)) return n;
            if (n.IsDirectory && path.StartsWith(n.FullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                n.IsExpanded = true;
                return FindNode(n.Children, path) ?? n;
            }
        }
        return null;
    }

    /// <summary>
    /// Enter: creates or renames. If the name isn't valid, it says so beside it and you keep typing.
    /// <paramref name="leaving"/> (when leaving the field): if not valid, it's left as it was without notice.
    /// </summary>
    private void CommitEdit(bool leaving)
    {
        if (_editingNode is not { } node) return;
        var text = (node.EditText ?? "").Trim();
        // Only the suggested extension, no name: as if nothing had been typed.
        if (node.IsPending && (text.Length == 0 || string.Equals(text, node.SuggestedExt, StringComparison.OrdinalIgnoreCase))) { CancelEdit(); return; }
        if (node.IsPending && !node.IsDirectory) text = Services.FileTemplates.ApplySuggestion(text, node.SuggestedExt);
        var error = node.IsPending
            ? _vm.CreateEntry(node.FullPath, text, node.IsDirectory)
            : _vm.RenameEntry(node, text);
        if (error is null)
        {
            _editingNode = null;
            node.IsEditing = false;
            _editingIn?.Remove(node);
            _editingIn = null;
            FileTree.Focus();
            return;
        }
        if (leaving) { CancelEdit(); return; }
        node.EditError = error;
    }

    private void CancelEdit()
    {
        if (_editingNode is not { } node) return;
        _editingNode = null;
        node.IsEditing = false;
        node.EditError = null;
        if (node.IsPending) _editingIn?.Remove(node);
        _editingIn = null;
    }

    // ───── The name field (it's in the tree's template) ─────

    /// <summary>On appearing: focus, and the name selected without the extension (like in Explorer).</summary>
    private void TreeNameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box || !box.IsVisible) return;
        Dispatcher.BeginInvoke(() =>
        {
            box.Focus();
            Keyboard.Focus(box);
            var t = box.Text ?? "";
            // New file with the extension already set: cursor in front, to type the name (the extension can be changed).
            if (box.DataContext is FileNode { IsPending: true, SuggestedExt: { } } && t.StartsWith('.')) { box.Select(0, 0); return; }
            int dot = box.DataContext is FileNode { IsDirectory: false } ? t.LastIndexOf('.') : -1;
            box.Select(0, dot > 0 ? dot : t.Length);
        }, DispatcherPriority.Input);
    }

    private void TreeNameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitEdit(leaving: false); e.Handled = true; }
        else if (e.Key == Key.Escape) { CancelEdit(); FileTree.Focus(); e.Handled = true; }
        else if (sender is TextBox { DataContext: FileNode n }) n.EditError = null; // when typing, drop the notice
    }

    private void TreeNameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // Opening the field's own right-click menu doesn't count as leaving.
        if (e.NewFocus is DependencyObject d && sender is DependencyObject box && IsInside(d, box)) return;
        if (sender is TextBox { DataContext: FileNode n } && n == _editingNode) CommitEdit(leaving: true);
    }

    /// <summary>F2 in the tree: rename the selection.</summary>
    private bool TreeKey(KeyEventArgs e)
    {
        if (e.Key == Key.F2 && FileTree.SelectedItem is FileNode node && _editingNode is null)
        {
            StartRename(node);
            return true;
        }
        return false;
    }

#if DEBUG
    internal void DevNew(bool directory, string name, string? inFolder)
    {
        StartNew(inFolder is null ? _vm.Root : Path.Combine(_vm.Root, inFolder), directory);
        if (_editingNode is { } n && name != "-") { n.EditText = name; } // «-»: as it comes out (with the suggested extension)
    }
    internal void DevRename(string relPath, string newName)
    {
        _vm.RevealInTree(Path.Combine(_vm.Root, relPath));
        if (FindNode(_vm.Tree, Path.Combine(_vm.Root, relPath)) is { } n) { StartRename(n); n.EditText = newName; }
    }
    internal string DevCommit() { CommitEdit(leaving: false); return _editingNode?.EditError ?? "ok"; }
    internal void DevCancel() => CancelEdit();
#endif
}
