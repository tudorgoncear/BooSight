using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Services;

namespace Boo.Workspace;

/// <summary>
/// Keyboard first and your habits: the command palette (Ctrl+K), your shortcuts, Vim mode, the editor the way you had it
/// in VS Code, your terminal, your git and your usual editor.
/// </summary>
public partial class WorkspaceWindow
{
    private CommandPalette _palette = null!;
    private VimMode _vim = null!;
    private List<string> _paletteFiles = [];
    private bool _paletteFilesLoading;

    private void InitHabits()
    {
        _palette = new CommandPalette((FrameworkElement)Content, _vm.Settings, Commands, MoreResults);
        _vim = new VimMode(Editor,
            save: () => _vm.SaveCommand.Execute(null),
            close: () => MenuCloseTab_Click(this, new RoutedEventArgs()),
            status: text =>
            {
                VimStatus.Text = text ?? "";
                VimStatus.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
            });
        ApplyEditorSettings();
        _vm.Settings.Changed += OnSettingsChanged;
        // Ctrl + wheel: editor font size, like in any Windows editor (and it's remembered).
        Editor.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            int step = e.Delta > 0 ? 1 : -1;
            SaveSettings(x => x.EditorFontSize = Math.Clamp((x.EditorFontSize ?? 14) + step, 9, 32));
            e.Handled = true;
        };
        DpiChanged += (_, _) => ApplyEditorSettings();
        Closed += (_, _) => _vm.Settings.Changed -= OnSettingsChanged;
    }

    private void OnSettingsChanged() => Dispatcher.InvokeAsync(ApplyEditorSettings);

    /// <summary>Font, size, tab width, word wrap and Vim, according to your settings (or those imported from VS Code).</summary>
    private IndentGuides? _indentGuides;

    private void ApplyEditorSettings()
    {
        var s = _vm.Settings.Current;
        if (s.EditorFont is { Length: > 0 } font) Editor.FontFamily = new FontFamily(font);
        else Editor.SetResourceReference(FontFamilyProperty, "Mono");
        Editor.FontSize = s.EditorFontSize ?? 14;
        Editor.Options.IndentationSize = Math.Clamp(s.TabSize, 1, 16);
        Editor.Options.ConvertTabsToSpaces = s.InsertSpaces;
        Editor.Options.ShowSpaces = Editor.Options.ShowTabs = s.ShowWhitespace;
        Editor.WordWrap = s.WordWrap;
        if (_indentGuides is not null) _indentGuides.Enabled = s.IndentGuides;
        // With word wrap, the continuation is indented a little: that way it isn't mistaken for a new line.
        Editor.Options.WordWrapIndentation = s.WordWrap ? Editor.FontSize * 1.2 : 0;
        // Small font at 100% scale: crisper when pixel-snapped. Big font (or a screen with more scaling): with its ideal
        // shape, which pixel-snapped shows steps on the curves.
        TextOptions.SetTextFormattingMode(Editor, VisualTreeHelper.GetDpi(this).DpiScaleX <= 1.0 && Editor.FontSize <= 16
            ? TextFormattingMode.Display : TextFormattingMode.Ideal);
        if (Editor.ShowLineNumbers != s.LineNumbers) { Editor.ShowLineNumbers = s.LineNumbers; ShapeGutter(); }
        ApplySplitEditorSettings();
        _vim.UseSystemClipboard = s.VimSystemClipboard;
        if (_vim.Enabled != s.VimMode) _vim.Enable(s.VimMode);
    }

    private void SaveSettings(Action<AppSettings> change)
    {
        var s = _vm.Settings.Current.Copy();
        change(s);
        _vm.Settings.Save(s);
    }

    // ─────────────────────────── Keys ───────────────────────────

    /// <summary>
    /// Before the usual shortcuts: the palette (Ctrl+K, Ctrl+Shift+P, F1) and your own shortcuts.
    /// In the terminal Ctrl+K belongs to the terminal (clear the line in bash): there the palette opens with F1 or Ctrl+Shift+P.
    /// </summary>
    private bool HandleHabitKeys(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keymap.Gesture(key, Keyboard.Modifiers) is not { } gesture) return false;
        bool inTerminal = InTerminal(); // also terminals placed next to the editors

        if (gesture is "ctrl+shift+p" or "f1" || (gesture == "ctrl+k" && !inTerminal))
        {
            if (_palette.IsOpen) _palette.Close(); else OpenPalette();
            return true;
        }
        if (HandleSearchKeys(key, Keyboard.Modifiers, inTerminal)) return true;
        if (inTerminal) return false;
        if (_vm.Settings.Current.KeyBindings.TryGetValue(gesture, out var id) && RunCommand(id)) return true;
        if (DefaultKeys.TryGetValue(gesture, out var builtIn) && RunCommand(builtIn)) return true;
        return false;
    }

    /// <summary>BooSight shortcuts that only exist in the palette (the rest go in OnPreviewKeyDown).</summary>
    private static readonly Dictionary<string, string> DefaultKeys = new()
    {
        ["f5"] = "boo.run",
        ["shift+f5"] = "boo.stopRun",
        ["ctrl+g"] = "boo.goLine",
        ["alt+z"] = "boo.wrap",
        ["ctrl+="] = "boo.fontBigger",
        ["ctrl+-"] = "boo.fontSmaller",
        ["ctrl+,"] = "boo.settings",
        ["ctrl+alt+enter"] = "boo.marksSeen",
        ["ctrl+l"] = "boo.openUrl",
        ["alt+left"] = "boo.viewLeft",
        ["alt+right"] = "boo.viewRight",
        ["ctrl+alt+left"] = "boo.navBack",
        ["ctrl+alt+right"] = "boo.navForward",
        ["f12"] = "boo.definition",
        ["f6"] = "boo.debug",
        ["shift+f12"] = "boo.references",
        ["f2"] = "boo.renameSymbol",
        ["shift+alt+f"] = "boo.format",
        ["ctrl+/"] = "boo.comment",
        ["ctrl+shift+7"] = "boo.comment", // Ctrl+/ on a Spanish keyboard (the / is on Shift+7)
        ["ctrl+numpad/"] = "boo.comment",
        ["ctrl+shift+m"] = "boo.problems",
        ["ctrl+pagedown"] = "boo.nextTab",
        ["ctrl+pageup"] = "boo.prevTab",
        ["ctrl+1"] = "boo.tab.1", ["ctrl+2"] = "boo.tab.2", ["ctrl+3"] = "boo.tab.3", ["ctrl+4"] = "boo.tab.4",
        ["ctrl+5"] = "boo.tab.5", ["ctrl+6"] = "boo.tab.6", ["ctrl+7"] = "boo.tab.7", ["ctrl+8"] = "boo.tab.8", ["ctrl+9"] = "boo.tab.9",
    };

    /// <summary>Settings (Ctrl+,), at the requested tab. The palette commands go along so they can be given shortcuts.</summary>
    public void OpenSettings(string? section = null) =>
        Views.SettingsWindow.Open(this, _vm.Settings, Commands().ToList(), section);

    private void MenuSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void MenuRules_Click(object sender, RoutedEventArgs e) => _vm.OpenSetup(this);

    private void MenuHandoff_Click(object sender, RoutedEventArgs e) => Views.HandoffWindow.Open(this, _vm.ProjectName);

    private static bool IsInside(DependencyObject d, DependencyObject container)
    {
        for (var p = d; p is not null; p = p is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(p) : LogicalTreeHelper.GetParent(p))
            if (p == container) return true;
        return false;
    }

    public void OpenPalette(string text = "")
    {
        LoadPaletteFiles();
        _palette.Open(text);
    }

    /// <summary>Runs a palette command by its id (from a custom shortcut). False if it doesn't exist or can't run now.</summary>
    private bool RunCommand(string id)
    {
        if (id == "boo.palette") { OpenPalette(); return true; }
        if (id == "boo.themes") { OpenPalette("tema "); return true; }
        var cmd = Commands().FirstOrDefault(c => c.Id == id);
        if (cmd is null || !(cmd.IsAvailable?.Invoke() ?? true)) return false;
        cmd.Run();
        return true;
    }

    /// <summary>The shortcut shown: yours if you changed it; otherwise, BooSight's.</summary>
    private string? Sc(string id, string? builtIn = null)
    {
        var mine = _vm.Settings.Current.KeyBindings.FirstOrDefault(kv => kv.Value == id).Key;
        return mine is not null ? Keymap.Pretty(mine) : builtIn;
    }

    // ─────────────────────────── Commands ───────────────────────────

    private PermissionCard? PendingPermission => _vm.Chat.OfType<PermissionCard>().LastOrDefault(c => c.IsPending);
    private ChangeSet? LastChange => _vm.Chat.OfType<ChangeSet>().LastOrDefault(c => !c.IsHistory);
    private RedoCard? LastRedo => _vm.Chat.OfType<RedoCard>().LastOrDefault(c => !c.IsDone);
    private bool HasCode => _vm.ActiveDocument is { IsDiff: false } && Editor.Document is not null;

    private IEnumerable<PaletteCommand> Commands()
    {
        var vm = _vm;
        var s = vm.Settings.Current;

        // IA
        var perm = PendingPermission;
        yield return new("boo.approve", Loc.T("Approve the pending permission"), Loc.T("AI"), () => vm.AllowPermissionCommand.Execute(PendingPermission),
            Sc("boo.approve"), Loc.T("approve allow yes ok aprobar permitir si vale"), () => PendingPermission is not null, perm?.Title);
        yield return new("boo.approveAlways", Loc.T("Always approve this permission"), Loc.T("AI"), () => vm.AllowPermissionAlwaysCommand.Execute(PendingPermission),
            Sc("boo.approveAlways"), Loc.T("always allow permitir siempre"), () => PendingPermission is not null, perm?.Title);
        yield return new("boo.deny", Loc.T("Deny the pending permission"), Loc.T("AI"), () => vm.DenyPermissionCommand.Execute(PendingPermission),
            Sc("boo.deny"), Loc.T("deny reject no denegar rechazar"), () => PendingPermission is not null, perm?.Title);
        var last = LastChange;
        yield return new("boo.undoAi", Loc.T("Undo the AI's last change"), Loc.T("AI"), () => { if (LastChange is { } set) vm.RevertAllCommand.Execute(set); },
            Sc("boo.undoAi"), Loc.T("undo revert go back deshacer revertir volver atras"), () => LastChange is not null, last?.Title);
        yield return new("boo.redoAi", Loc.T("Redo what you undid"), Loc.T("AI"), () => { if (LastRedo is { } r) vm.RedoCommand.Execute(r); },
            Sc("boo.redoAi"), Loc.T("redo rehacer"), () => LastRedo is not null);
        yield return new("boo.lastChange", Loc.T("Go to the AI's last change"), Loc.T("AI"), () => { if (LastChange is { } set) vm.ScrollTo(set); },
            Sc("boo.lastChange"), Loc.T("review decisions changes revisar decisiones cambios"), () => LastChange is not null, last?.Title);
        yield return new("boo.stop", Loc.T("Stop the AI"), Loc.T("AI"), () => vm.StopCommand.Execute(null), Sc("boo.stop"), Loc.T("stop cancel halt parar detener cancelar"), () => vm.IsBusy);
        yield return new("boo.newChat", Loc.T("New conversation"), Loc.T("AI"), () => vm.NewConversationCommand.Execute(null), Sc("boo.newChat"), Loc.T("new chat clear chat nuevo limpiar"));
        yield return new("boo.focusChat", Loc.T("Write to the AI"), Loc.T("AI"), () => { ChatInput.Focus(); ChatInput.CaretIndex = ChatInput.Text.Length; }, Sc("boo.focusChat"), Loc.T("chat ask message preguntar mensaje"));
        yield return new("boo.why", Loc.T("Why is this line like this?"), Loc.T("AI"), WhyHere, Sc("boo.why"), Loc.T("why explanation blame decision line porque explicacion linea"), () => HasCode,
            HasCode ? Loc.F("line {0}", Editor.TextArea.Caret.Line) : null);
        yield return new("boo.askLine", Loc.T("Ask the AI about this line"), Loc.T("AI"), AskAboutLine, Sc("boo.askLine"), Loc.T("ask selection code explain preguntar seleccion codigo explicar"), () => HasCode);
        foreach (var m in vm.Permissions)
        {
            var mode = m;
            yield return new($"boo.mode.{mode.Mode}", Loc.F("Permissions: {0}", mode.Label), Loc.T("AI"), () => vm.Mode = mode, Sc($"boo.mode.{mode.Mode}"),
                Loc.T("mode permissions modo permisos ") + mode.Tooltip, () => vm.Mode != mode && !vm.IsBusy, mode.Tooltip);
        }
        foreach (var p in vm.Providers.ToList())
        {
            var provider = p;
            yield return new($"boo.provider.{provider.Name}", Loc.F("Use {0}", provider.Name), Loc.T("AI"), () => vm.SelectedProvider = provider, null,
                Loc.T("agent ai model switch agente ia modelo cambiar ") + provider.Kind, () => vm.SelectedProvider != provider && !vm.IsBusy, provider.Kind);
        }
        yield return new("boo.attach", Loc.T("Attach an image to the message"), Loc.T("AI"), () => vm.AttachImagesCommand.Execute(null), Sc("boo.attach"), Loc.T("image screenshot photo imagen captura foto"));
        yield return new("boo.agents", Loc.T("Install or set up agents…"), Loc.T("AI"), () => vm.ConfigureAgentsCommand.Execute(null), null, Loc.T("claude codex gemini agents agentes"));
        yield return new("boo.apis", Loc.T("Set up APIs…"), Loc.T("AI"), () => vm.ConfigureApisCommand.Execute(null), null, Loc.T("api key openai model modelo"));
        yield return new("boo.models", Loc.T("Models for your PC (free, no account)…"), Loc.T("AI"), () => vm.OpenModelStoreCommand.Execute(null), null,
            Loc.T("ollama local free model install download qwen llama no subscription"));
        yield return new("boo.architecture", Loc.T("See the project's architecture"), Loc.T("AI"), OpenArchitecture, Sc("boo.architecture"), Loc.T("diagram mermaid layers diagrama capas"));
        yield return new("boo.focus", Loc.T("Focus mode"), Loc.T("AI"), () => vm.ToggleFocus(), Sc("boo.focus", "Ctrl+Alt+M"), Loc.T("do not disturb quiet zen no molestar silencio"));
        yield return new("boo.glossary", Loc.T("Your glossary"), Loc.T("AI"), () => MainVm?.ShowGlossaryCommand.Execute(null), null, Loc.T("concepts learn conceptos aprender"));
        yield return new("boo.explanations", Loc.T("See all explanations"), Loc.T("AI"), ShowMain, null, Loc.T("explanations decisions list explicaciones decisiones lista boo"));

        // Ver
        yield return new("boo.phone", Loc.T("See it on your phone"), Loc.T("View"), async () => { OpenBrowser(); await BrowserPanel.SetDeviceAsync("iphone", false); },
            Sc("boo.phone"), Loc.T("phone mobile iphone responsive movil telefono"));
        yield return new("boo.browser", Loc.T("Open the browser"), Loc.T("View"), () => OpenBrowser(), Sc("boo.browser"), Loc.T("web page localhost pagina"));
        yield return new("boo.openUrl", Loc.T("Open an address in the browser…"), Loc.T("View"), () => { OpenBrowser(); BrowserPanel.FocusAddress(); },
            Sc("boo.openUrl", "Ctrl+L"), Loc.T("url address web page localhost browser open type direccion pagina navegador abrir escribir"));
        if (!vm.IsGeneralChat)
        {
            yield return new("boo.run", Loc.T("Run the project"), Loc.T("View"), RunOrStop, Sc("boo.run", "F5"), Loc.T("run start launch server debug"));
            yield return new("boo.stopRun", Loc.T("Stop the project"), Loc.T("View"), () => StopRun(close: false), Sc("boo.stopRun", Loc.T("Shift+F5")), Loc.T("stop kill end"),
                () => IsRunning);
            yield return new("boo.tests", Loc.T("Run tests"), Loc.T("View"), () => { if (_testTargets.Count == 1) RunTests(_testTargets); else Tests_Click(this, new RoutedEventArgs()); },
                Sc("boo.tests"), Loc.T("tests unit pytest jest vitest dotnet test"), () => _testTargets.Count > 0);
            yield return new("boo.templates", Loc.T("New file templates"), Loc.T("File"), OpenTemplatesFolder, null,
                Loc.T("template new file class namespace customize"));
            yield return new("boo.pickRun", Loc.T("Choose what to run"), Loc.T("View"), () => RunPick_Click(this, new RoutedEventArgs()), null, Loc.T("project run choose language target"));
        }
        foreach (var c in CodeCommands()) yield return c;
        foreach (var c in DebugCommands()) yield return c;
        yield return new("boo.terminal", Loc.T("Open or fold the terminal"), Loc.T("View"), ToggleTerminal, Sc("boo.terminal", Loc.T("Ctrl+`")), Loc.T("console shell consola"));
        yield return new("boo.newTerminal", Loc.T("New terminal"), Loc.T("View"), () => NewTerminal(vm.Root), Sc("boo.newTerminal"), Loc.T("console shell another consola otra"));
        yield return new("boo.tasks", Loc.T("Tasks and TODOs in the code"), Loc.T("View"), () => OpenTasks(), Sc("boo.tasks", Loc.T("Ctrl+Shift+T")), Loc.T("todo pending tasks pendientes"));
        yield return new("boo.tools", Loc.T("Project tools"), Loc.T("View"), () => OpenTools_Click(this, new RoutedEventArgs()), Sc("boo.tools"), "herramientas");
        yield return new("boo.changes", Loc.T("See this file's changes"), Loc.T("View"), () => vm.ShowEditorChangesCommand.Execute(null), Sc("boo.changes"),
            Loc.T("diff changes green red git cambios verde rojo"), () => vm.ActiveDocument?.BaselineLabel is not null);
        yield return new("boo.mdPreview", Loc.T("Markdown: preview or text"), Loc.T("View"), ToggleMdPreview, Sc("boo.mdPreview", Loc.T("Ctrl+Shift+V")), Loc.T("md readme"),
            () => IsMarkdown(vm.ActiveDocument));
        foreach (var (tag, name) in new[] { ("tradicional", Loc.T("Classic")), ("oscuro", Loc.T("Dark")), ("claro", Loc.T("Light")) })
            yield return new($"boo.theme.{tag}", Loc.F("Theme: {0}", name), Loc.T("View"), () => Themes.ThemeManager.Choose(tag), null, Loc.T("theme colors tema colores"),
                () => !string.Equals(Themes.ThemeManager.Current, tag, StringComparison.OrdinalIgnoreCase));

        // Search
        yield return new("boo.find", Loc.T("Find in this file"), Loc.T("Search"), OpenFind, Sc("boo.find", "Ctrl+F"), Loc.T("search find text buscar encontrar texto"), () => HasCode);
        yield return new("boo.searchProject", Loc.T("Search the whole project"), Loc.T("Search"), OpenProjectSearch, Sc("boo.searchProject", Loc.T("Ctrl+Shift+F")),
            Loc.T("search find grep text folders all files buscar encontrar texto carpetas todos los archivos"));

        // File
        yield return new("boo.findFile", Loc.T("Find a file"), Loc.T("File"), () => MenuFindFile_Click(this, new RoutedEventArgs()), Sc("boo.findFile", "Ctrl+P"), Loc.T("open file search abrir archivo buscar"));
        yield return new("boo.openEditors", Loc.T("Open files"), Loc.T("File"), () => FileSearchPopup.IsOpen = true, Sc("boo.openEditors", "Ctrl+Alt+↓"), Loc.T("tabs pestañas"), () => vm.Documents.Count > 0);
        yield return new("boo.save", Loc.T("Save"), Loc.T("File"), () => vm.SaveCommand.Execute(null), Sc("boo.save", "Ctrl+S"), "save", () => vm.ActiveDocument is not null);
        yield return new("boo.saveAll", Loc.T("Save all"), Loc.T("File"), vm.SaveAll, Sc("boo.saveAll", Loc.T("Ctrl+Shift+S")), Loc.T("save all guardar todo"));
        yield return new("boo.closeTab", Loc.T("Close tab"), Loc.T("File"), () => MenuCloseTab_Click(this, new RoutedEventArgs()), Sc("boo.closeTab", "Ctrl+W"), "cerrar", () => vm.ActiveDocument is not null);
        yield return new("boo.openProject", Loc.T("Open another project…"), Loc.T("File"), () => MenuOpenProject_Click(this, new RoutedEventArgs()), Sc("boo.openProject", Loc.T("Ctrl+Shift+O")), Loc.T("folder project carpeta proyecto"));
        yield return new("boo.newProject", Loc.T("Create new project…"), Loc.T("File"), () => MenuNewProject_Click(this, new RoutedEventArgs()), null, Loc.T("new template nuevo plantilla"));
        // Alt+← / Alt+→ were already switching views: history goes with Ctrl+Alt (and the mouse's side buttons).
        yield return new("boo.navBack", Loc.T("Go back to where you were (previous file)"), Loc.T("View"), () => NavGo(back: true, 1),
            Sc("boo.navBack", "Ctrl+Alt+←"), Loc.T("back previous history navigate last file"));
        yield return new("boo.navForward", Loc.T("Go forward (history)"), Loc.T("View"), () => NavGo(back: false, 1),
            Sc("boo.navForward", "Ctrl+Alt+→"), Loc.T("forward next history navigate"));
        yield return new("boo.viewLeft", Loc.T("Go to the view on the left (Tools ← code ← browser)"), Loc.T("View"), () => StepView(-1),
            Sc("boo.viewLeft", "Alt+←"), Loc.T("tools code browser view left switch panel herramientas codigo navegador vista izquierda cambiar"));
        yield return new("boo.viewRight", Loc.T("Go to the view on the right (Tools → code → browser)"), Loc.T("View"), () => StepView(+1),
            Sc("boo.viewRight", "Alt+→"), Loc.T("tools code browser view right switch panel herramientas codigo navegador vista derecha cambiar"));
        yield return new("boo.nextTab", Loc.T("Next tab"), Loc.T("File"), () => vm.StepTab(+1), Sc("boo.nextTab", Loc.T("Ctrl+PgDn")), Loc.T("next tab pestaña siguiente"), () => vm.Documents.Count > 1);
        yield return new("boo.prevTab", Loc.T("Previous tab"), Loc.T("File"), () => vm.StepTab(-1), Sc("boo.prevTab", Loc.T("Ctrl+PgUp")), Loc.T("previous tab pestaña anterior"), () => vm.Documents.Count > 1);
        for (int n = 1; n <= 9; n++)
        {
            int tab = n;
            yield return new($"boo.tab.{tab}", tab == 9 ? Loc.T("Go to the last tab") : Loc.F("Go to tab {0}", tab), Loc.T("File"), () => vm.GoToTab(tab),
                Sc($"boo.tab.{tab}", $"Ctrl+{tab}"), Loc.T("tab number pestaña numero"), () => vm.Documents.Count >= Math.Min(tab, 1) && (tab == 9 || tab <= vm.Documents.Count),
                tab == 9 ? vm.Documents.LastOrDefault()?.FileName : tab <= vm.Documents.Count ? vm.Documents[tab - 1].FileName : null);
        }
        yield return new("boo.closeOthers", Loc.T("Close the other tabs"), Loc.T("File"), () => vm.CloseOthersCommand.Execute(vm.ActiveDocument), Sc("boo.closeOthers"),
            Loc.T("close other tabs others cerrar otras demas pestañas"), () => vm.Documents.Count > 1);
        yield return new("boo.closeSaved", Loc.T("Close saved tabs"), Loc.T("File"), () => vm.CloseSavedCommand.Execute(null), Sc("boo.closeSaved"),
            Loc.T("close saved unchanged tabs cerrar guardadas sin cambios pestañas"), () => vm.Documents.Any(d => !d.IsDirty));
        yield return new("boo.closeAll", Loc.T("Close all tabs"), Loc.T("File"), () => vm.CloseAllCommand.Execute(null), Sc("boo.closeAll"),
            Loc.T("close all tabs cerrar todas pestañas"), () => vm.Documents.Count > 0);
        yield return new("boo.reopenTab", Loc.T("Reopen closed tab"), Loc.T("File"), () => vm.ReopenClosedCommand.Execute(null), Sc("boo.reopenTab"),
            Loc.T("reopen undo close tab reabrir deshacer cerrar pestaña"));
        yield return new("boo.pinTab", vm.ActiveDocument?.IsPinned == true ? Loc.T("Unpin this tab") : Loc.T("Pin this tab"), Loc.T("File"),
            () => vm.TogglePinCommand.Execute(null), Sc("boo.pinTab"), Loc.T("pin unpin tab fijar anclar chincheta pestaña desfijar"), () => vm.ActiveDocument is not null);
        yield return new("boo.keepOpen", Loc.T("Keep this tab open"), Loc.T("File"), () => vm.KeepOpenCommand.Execute(null), Sc("boo.keepOpen"),
            Loc.T("keep pin preview tab mantener fijar vista previa pestaña"), () => vm.ActiveDocument?.IsPreview == true);
        yield return new("boo.reloadTree", Loc.T("Reload the file tree"), Loc.T("File"), () => vm.ReloadTreeCommand.Execute(null), Sc("boo.reloadTree"), "refrescar");
        yield return new("boo.closeProject", Loc.T("Close the project"), Loc.T("File"), Close, null, Loc.T("exit close window salir cerrar ventana"));

        // Editor
        yield return new("boo.vim", s.VimMode ? Loc.T("Vim mode: turn off") : Loc.T("Vim mode: turn on"), Loc.T("Editor"), () => SaveSettings(x => x.VimMode = !x.VimMode),
            Sc("boo.vim"), Loc.T("vim vi keys modal hjkl teclas"));
        yield return new("boo.wrap", s.WordWrap ? Loc.T("Word wrap: turn off") : Loc.T("Word wrap: turn on"), Loc.T("Editor"), () => SaveSettings(x => x.WordWrap = !x.WordWrap),
            Sc("boo.wrap", "Alt+Z"), Loc.T("word wrap long lines lineas largas"));
        yield return new("boo.fontBigger", Loc.T("Bigger editor font"), Loc.T("Editor"), () => SaveSettings(x => x.EditorFontSize = Math.Min(32, (x.EditorFontSize ?? 14) + 1)),
            Sc("boo.fontBigger", "Ctrl++"), Loc.T("zoom bigger size aumentar tamaño"));
        yield return new("boo.fontSmaller", Loc.T("Smaller editor font"), Loc.T("Editor"), () => SaveSettings(x => x.EditorFontSize = Math.Max(9, (x.EditorFontSize ?? 14) - 1)),
            Sc("boo.fontSmaller", "Ctrl+-"), Loc.T("zoom smaller size reducir tamaño"));
        yield return new("boo.indentGuides", s.IndentGuides ? Loc.T("Hide indent guides") : Loc.T("Show indent guides"), Loc.T("Editor"),
            () => SaveSettings(x => x.IndentGuides = !x.IndentGuides), Sc("boo.indentGuides"), Loc.T("indent guides tab vertical lines braces guias sangria tabulacion lineas verticales llaves"));
        yield return new("boo.whitespace", s.ShowWhitespace ? Loc.T("Hide spaces and tabs") : Loc.T("Show spaces and tabs"), Loc.T("Editor"),
            () => SaveSettings(x => x.ShowWhitespace = !x.ShowWhitespace), null, Loc.T("whitespace spaces espacios blancos"));
        yield return new("boo.goLine", Loc.T("Go to line…"), Loc.T("Editor"), () => OpenPalette(":"), Sc("boo.goLine", "Ctrl+G"), Loc.T("line number goto linea numero"), () => HasCode);

        yield return new("boo.settings", Loc.T("Settings"), Loc.T("Settings"), () => OpenSettings(), Sc("boo.settings", "Ctrl+,"), Loc.T("settings preferences options configuration ajustes preferencias opciones configuracion"));
        foreach (var (tag, name, words) in global::Boo.MainWindow.SettingsSections)
        {
            var section = tag;
            yield return new($"boo.settings.{section}", Loc.F("Settings: {0}", name), Loc.T("Settings"), () => OpenSettings(section), Sc($"boo.settings.{section}"), "ajustes " + words);
        }
        yield return new("boo.marksSeen", Loc.T("Seen: clear the AI's marks from this file"), Loc.T("Editor"), () => vm.MarkChangesSeenCommand.Execute(vm.ActiveDocument),
            Sc("boo.marksSeen", Loc.T("Ctrl+Alt+Enter")), Loc.T("marks green seen reviewed changes ai marcas verde visto revisado cambios ia"), () => vm.ActiveDocument?.MarksKey is not null);
        yield return new("boo.tokens", Loc.T("Token usage…"), Loc.T("AI"), OpenTokens, Sc("boo.tokens"), Loc.T("tokens context usage spend clear compact contexto consumo gasto uso compactar"));
        yield return new("boo.handoff", Loc.T("Session handoff…"), Loc.T("AI"), () => Views.HandoffWindow.Open(this, vm.ProjectName), Sc("boo.handoff"),
            Loc.T("handoff clear session notes continue traspaso sesion notas continuar"));
        yield return new("boo.rules", Loc.T("AI rules"), Loc.T("Settings"), () => _vm.OpenSetup(this), Sc("boo.rules"), Loc.T("rules setup connect explain detail ai normas reglas conectar explicar detalle ia"));

        // Habits: VS Code, your terminal, your git, your editor
        if (VsCodeImport.Find().FirstOrDefault() is { } source)
        {
            yield return new("boo.import", Loc.T("Import settings from another editor"), Loc.T("Habits"), () => ImportFrom(source), null,
                Loc.T("import vscode vs code cursor shortcuts theme font vim settings keybindings importar atajos tema letra"));
        }
        var shellNow = Habits.ShellFor(s.TerminalShell);
        foreach (var sh in Habits.Shells())
        {
            var shell = sh;
            yield return new($"boo.shell.{shell.Id}", Loc.F("Terminal: use {0}", shell.Name), Loc.T("Habits"), () => { SaveSettings(x => x.TerminalShell = shell.Id); NewTerminal(vm.Root); },
                null, Loc.T("terminal shell console bash powershell cmd wsl consola"), () => shell.Id != shellNow.Id);
        }
        foreach (var c in GitCommands()) yield return c;
        yield return new("boo.feedback", Loc.T("Send a problem or an idea…"), Loc.T("Help"), () => Views.FeedbackDialog.Open(this), null,
            Loc.T("problem error bug idea suggestion feedback send report issue"));
        if (Ai.ProcessRunner.FindOnPath("git") is not null && Directory.Exists(Path.Combine(vm.Root, ".git")))
        {
            yield return new("boo.git.status", Loc.T("Git: what changed (git status)"), Loc.T("Git"), () => NewTerminal(vm.Root, Loc.T("git status")), Sc("boo.git.status"), Loc.T("git status changes commit estado cambios"));
            yield return new("boo.git.log", Loc.T("Git: latest commits (git log)"), Loc.T("Git"), () => NewTerminal(vm.Root, "git log --oneline -n 20"), Sc("boo.git.log"), Loc.T("git history commits log historial"));
            yield return new("boo.git.diff", Loc.T("Git: uncommitted differences (git diff)"), Loc.T("Git"), () => NewTerminal(vm.Root, "git diff --stat"), Sc("boo.git.diff"), Loc.T("git diff changes cambios"));
            foreach (var (command, name) in Habits.TerminalGitTools())
            {
                var c = command;
                yield return new($"boo.git.{c}", Loc.F("Git: open {0}", name), Loc.T("Git"), () => NewTerminal(vm.Root, c), null, "git " + c);
            }
        }
        foreach (var t in Habits.Tools())
        {
            var tool = t;
            bool file = tool.Kind == "editor" && HasCode;
            var title = tool.Kind switch
            {
                "editor" => file ? Loc.F("Open this file in {0}", tool.Name) : Loc.F("Open the project in {0}", tool.Name),
                "git" => Loc.F("Open the project in {0}", tool.Name),
                _ => Loc.F("Open the folder in {0}", tool.Name),
            };
            yield return new($"boo.tool.{tool.Id}", title, tool.Kind == "git" ? Loc.T("Git") : Loc.T("Habits"), () => StartTool(tool), null,
                Loc.T("open external editor abrir externo ") + tool.Name, Detail: file ? Loc.F("line {0}", Editor.TextArea.Caret.Line) : null);
        }
        yield return new("boo.keys", Loc.T("Keyboard shortcuts"), Loc.T("Help"), () => MenuShortcuts_Click(this, new RoutedEventArgs()), null, Loc.T("keys help shortcuts teclas ayuda atajos"));
        if (Services.Accounts.Available)
            yield return new("boo.account", Loc.T("Your account and plan…"), Loc.T("Help"), () => Views.AccountWindow.Open(this), null, Loc.T("account plan pro license sign in"));
        // What extensions add (the paid plans)
        foreach (var c in Services.Extensions.Commands.ToList())
        {
            var command = c;
            yield return new(command.Id, command.Title, Loc.T("Pro"), () => Services.Extensions.Run(command, this), null, command.Keywords);
        }
    }

    /// <summary>Besides commands: «:120» goes to that line, and what looks like a file searches project files.</summary>
    private IEnumerable<PaletteCommand> MoreResults(string text)
    {
        if (Regex.Match(text, @"^:?\s*(\d+)$") is { Success: true } m && HasCode && int.TryParse(m.Groups[1].Value, out int ln))
        {
            yield return new("goto", Loc.F("Go to line {0}", ln), Loc.T("Editor"), () => GoToLine(ln));
            yield break;
        }
        if (text.Length < 2 || text.StartsWith(':')) yield break;
        var q = text.Replace('\\', '/').ToLowerInvariant();
        var hits = _paletteFiles
            .Select(f => (f, name: Path.GetFileName(f).ToLowerInvariant(), rel: Path.GetRelativePath(_vm.Root, f).Replace('\\', '/').ToLowerInvariant()))
            .Where(x => x.name.Contains(q) || (q.Contains('/') && x.rel.Contains(q)))
            .OrderBy(x => x.name.StartsWith(q) ? 0 : 1).ThenBy(x => x.rel.Length)
            .Take(6);
        foreach (var (full, _, rel) in hits)
        {
            var path = full;
            yield return new("file:" + path, Path.GetFileName(path), Loc.T("File"),
                () => _vm.OpenFileCommand.Execute(new FileNode(Path.GetFileName(path), path, false)), Detail: Path.GetDirectoryName(rel)?.Replace('\\', '/'));
        }
    }

    private void LoadPaletteFiles()
    {
        if (_paletteFilesLoading) return;
        _paletteFilesLoading = true;
        var roots = new[] { _vm.Root }.Concat(_vm.ExtraFolders).ToList();
        _ = Task.Run(() => roots.SelectMany(ProjectFiles.Enumerate).Take(ProjectFiles.MaxFiles).ToList())
            .ContinueWith(t => { if (t.IsCompletedSuccessfully) _paletteFiles = t.Result; _paletteFilesLoading = false; }, TaskScheduler.Default);
    }

    // ─────────────────────────── What they do ───────────────────────────

    private ViewModels.MainViewModel? MainVm => Application.Current.MainWindow?.DataContext as ViewModels.MainViewModel;

    private static void ShowMain()
    {
        if (Application.Current.MainWindow is not { } main) return;
        if (!main.IsVisible) main.Show();
        if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
        main.Activate();
    }

    private void OpenArchitecture()
    {
        var open = Application.Current.Windows.OfType<ArchitectureWindow>().FirstOrDefault(w => w.Owner == this);
        if (open is not null) open.Activate();
        else new ArchitectureWindow(_vm) { Owner = this }.Show();
    }

    /// <summary>
    /// The why of the cursor's line: if the AI explained a decision there, that explanation opens;
    /// otherwise, the question is written in the chat with the line as context, ready to send.
    /// </summary>
    private void WhyHere()
    {
        int line = Editor.TextArea.Caret.Line;
        if (_vm.ActiveDocument is not { } active) return;
        if (_whyMarks?.At(line) is { Count: > 0 } found)
        {
            MainVm?.ShowExplanation(found[^1].Id);
            ShowMain();
            return;
        }
        AskAboutLine(Loc.F("Why is line {0} of {1} like this? There was no decision explained there.", line, active.RelPath));
    }

    private void AskAboutLine() => AskAboutLine(null);

    private void AskAboutLine(string? question)
    {
        if (Editor.Document is null || _vm.ActiveDocument is not { } doc) return;
        // With no selection, the line is selected: that way it goes as the message's context.
        if (Editor.SelectionLength == 0)
        {
            var l = Editor.Document.GetLineByNumber(Editor.TextArea.Caret.Line);
            Editor.Select(l.Offset, l.Length);
        }
        var sel = _vm.GetSelection?.Invoke();
        _vm.IncludeContext = true;
        _vm.Input = question ?? (sel is { } s && s.FromLine != s.ToLine
            ? Loc.F("Explain lines {0}–{1} of {2} to me: ", s.FromLine, s.ToLine, doc.RelPath)
            : Loc.F("Explain line {0} of {1}: ", sel?.FromLine ?? Editor.TextArea.Caret.Line, doc.RelPath));
        ChatInput.Focus();
        ChatInput.CaretIndex = ChatInput.Text.Length;
    }

    private void GoToLine(int line)
    {
        if (Editor.Document is null) return;
        var l = Editor.Document.GetLineByNumber(Math.Clamp(line, 1, Editor.Document.LineCount));
        Editor.TextArea.Caret.Offset = l.Offset;
        Editor.ScrollTo(l.LineNumber, 0);
        Editor.Focus();
    }

    private void StartTool(Habits.Tool tool)
    {
        string? file = tool.Kind == "editor" && HasCode ? _vm.ActiveDocument!.FullPath : null;
        int? line = file is null ? null : Editor.TextArea.Caret.Line;
        if (tool.Start(_vm.Root, file, line) is not { } psi) return;
        try { System.Diagnostics.Process.Start(psi); }
        catch (Exception ex) { Troubles.Report(Doctor.Failed(Loc.F("Couldn't open {0}", tool.Name), ex)); }
    }

    private void ImportFrom(VsCodeImport.Source source)
    {
        var (settings, done, skipped) = VsCodeImport.Apply(source, _vm.Settings.Current);
        var extra = Views.BooDialog.Stack(
            done.Count > 0 ? Views.BooDialog.Bullets(done, Loc.T("Will be imported"), "✓", "Ok") : null,
            skipped.Count > 0 ? Views.BooDialog.Bullets(skipped, Loc.T("Won't be imported"), "–", "TextFaint") : null);
        if (done.Count == 0) { Views.BooDialog.Info(this, Loc.T("No settings to import"), Loc.T("None of it can be used in BooSight."), extra); return; }
        if (!Views.BooDialog.Confirm(this, Loc.T("Apply these settings?"), Loc.T("You can change it later in Settings (Ctrl+,)."), Loc.T("Apply"), extra: extra)) return;
        bool themeChanged = settings.Theme != _vm.Settings.Current.Theme;
        _vm.Settings.Save(settings);
        if (themeChanged && settings.Theme is { } theme) Themes.ThemeManager.Choose(theme);
    }
}
