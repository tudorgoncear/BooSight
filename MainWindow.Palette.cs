using System.Windows;
using System.Windows.Input;
using Boo.Services;
using Boo.Workspace;

namespace Boo;

/// <summary>Ctrl+K on the home window too: open a recent project, create one, the glossary, the theme, Vim…</summary>
public partial class MainWindow
{
    private CommandPalette? _palette;

    /// <summary>Ctrl+K, F1 or Ctrl+Shift+P. Returns true if the key was for the palette.</summary>
    private bool HandlePaletteKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var gesture = Keymap.Gesture(key, Keyboard.Modifiers);
        if (gesture is not ("ctrl+k" or "ctrl+shift+p" or "f1") || _vm is null) return false;
        _palette ??= new CommandPalette((FrameworkElement)Content, _vm.Settings, HomeCommands);
        if (_palette.IsOpen) _palette.Close(); else _palette.Open();
        return true;
    }

    private IEnumerable<PaletteCommand> HomeCommands()
    {
        var vm = _vm!;
        var start = vm.Start;
        start.RefreshRecent();
        foreach (var r in start.Recent.Take(12).ToList())
        {
            var item = r;
            yield return new($"home.recent.{item.Path}", Loc.F("Open {0}", item.Name), Loc.T("Project"), () => start.OpenRecentCommand.Execute(item),
                null, Loc.T("open recent project abrir reciente proyecto ") + item.Path, Detail: item.Folder);
        }
        yield return new("home.new", Loc.T("Create new project…"), Loc.T("Project"), () => start.NewProjectCommand.Execute(null), null, Loc.T("new template nuevo plantilla"));
        yield return new("home.openFolder", Loc.T("Open a folder…"), Loc.T("Project"), () => start.OpenFolderCommand.Execute(null), null, Loc.T("folder open carpeta abrir"));
        yield return new("home.space", Loc.T("New space with several projects…"), Loc.T("Project"), () => start.NewSpaceCommand.Execute(null), null, Loc.T("microservices space microservicios espacio"));
        yield return new("home.connect", Loc.T("Connect a project to BooSight…"), Loc.T("Project"), () => start.ConnectProjectCommand.Execute(null), null, Loc.T("connect mcp claude conectar"));
        yield return new("home.home", Loc.T("Home"), Loc.T("View"), () => vm.ShowHomeCommand.Execute(null), null, Loc.T("home start inicio"), () => !vm.IsHome);
        yield return new("home.explanations", Loc.T("Explanations"), Loc.T("View"), () => vm.ShowExplanationsCommand.Execute(null), null, Loc.T("explanations decisions explicaciones decisiones"), () => vm.IsHome);
        yield return new("home.glossary", Loc.T("Your glossary"), Loc.T("View"), () => vm.ShowGlossaryCommand.Execute(null), null, Loc.T("concepts learn conceptos aprender"));
        yield return new("home.focus", Loc.T("Focus mode"), Loc.T("View"), () => vm.ToggleFocusCommand.Execute(null), "Ctrl+Alt+M", Loc.T("do not disturb quiet silence no molestar silencio"));
        foreach (var (tag, name) in new[] { ("tradicional", Loc.T("Classic")), ("oscuro", Loc.T("Dark")), ("claro", Loc.T("Light")) })
            yield return new($"boo.theme.{tag}", Loc.F("Theme: {0}", name), Loc.T("View"), () => Themes.ThemeManager.Choose(tag), null, Loc.T("theme colors tema colores"),
                () => Themes.ThemeManager.Current != tag);
        yield return new("home.settings", Loc.T("Settings"), Loc.T("Settings"), () => vm.OpenSettingsCommand.Execute(null), "Ctrl+,", Loc.T("settings preferences options configuration ajustes preferencias opciones configuracion"));
        foreach (var (tag, name, words) in SettingsSections)
            yield return new($"home.settings.{tag}", Loc.F("Settings: {0}", name), Loc.T("Settings"), () => vm.OpenSettingsCommand.Execute(tag), null, "ajustes " + words);
        if (vm.Settings.Current.LastProjectFolder is { } lastRoot && System.IO.Directory.Exists(lastRoot))
            yield return new("home.tokens", Loc.F("Token usage of {0}…", new System.IO.DirectoryInfo(lastRoot).Name), Loc.T("AI"), () => Views.TokensWindow.Open(this, lastRoot), null,
                Loc.T("tokens context usage spend contexto consumo gasto uso"));
        yield return new("boo.feedback", Loc.T("Send a problem or an idea…"), Loc.T("Help"), () => Views.FeedbackDialog.Open(this), null,
            Loc.T("problem error bug idea suggestion feedback send report issue"));
        yield return new("home.handoff", Loc.T("Session handoff…"), Loc.T("AI"), () => Views.HandoffWindow.Open(this), null, Loc.T("handoff clear session notes continue traspaso sesion notas continuar"));
        yield return new("home.rules", Loc.T("AI rules"), Loc.T("Settings"), () => vm.OpenSetupCommand.Execute(null), null, Loc.T("rules setup connect explain detail ai normas reglas conectar explicar detalle ia"));
        var s = vm.Settings.Current;
        yield return new("boo.vim", s.VimMode ? Loc.T("Vim mode: turn off") : Loc.T("Vim mode: turn on"), Loc.T("Editor"),
            () => { var c = vm.Settings.Current.Copy(); c.VimMode = !c.VimMode; vm.Settings.Save(c); }, null, Loc.T("vim vi keys teclas"));
        if (VsCodeImport.Find().FirstOrDefault() is { } source)
        {
            yield return new("boo.import", Loc.T("Import settings from another editor"), Loc.T("Habits"), () => Import(source), null,
                Loc.T("import vscode vs code cursor shortcuts theme font vim importar atajos tema letra"));
        }
        if (Accounts.Available)
            yield return new("boo.account", Loc.T("Your account and plan…"), Loc.T("Help"), () => Views.AccountWindow.Open(this), null, Loc.T("account plan pro license sign in"));
        foreach (var c in Extensions.Commands.ToList())
        {
            var command = c;
            yield return new(command.Id, command.Title, Loc.T("Pro"), () => Extensions.Run(command, this), null, command.Keywords);
        }
    }

    /// <summary>The Settings tabs, to reach each of them from the palette.</summary>
    internal static readonly (string Tag, string Name, string Words)[] SettingsSections =
    [
        ("appearance", Loc.T("Appearance"), Loc.T("theme colors dark light tema colores oscuro claro")),
        ("editor", Loc.T("Editor"), Loc.T("font size tab spaces wrap line vim letra fuente tamaño tabulacion espacios ajuste linea")),
        ("terminal", Loc.T("Terminal"), Loc.T("shell console powershell cmd bash wsl consola")),
        ("shortcuts", Loc.T("Keyboard shortcuts"), Loc.T("keys shortcuts keybindings teclas atajos")),
        ("notifications", Loc.T("Notifications"), Loc.T("notifications alerts browser tasks notificaciones avisos navegador tareas")),
    ];

    private void Import(VsCodeImport.Source source)
    {
        var settings = _vm!.Settings;
        var (next, done, skipped) = VsCodeImport.Apply(source, settings.Current);
        var extra = Views.BooDialog.Stack(
            done.Count > 0 ? Views.BooDialog.Bullets(done, Loc.T("Will be imported"), "✓", "Ok") : null,
            skipped.Count > 0 ? Views.BooDialog.Bullets(skipped, Loc.T("Won't be imported"), "–", "TextFaint") : null);
        if (done.Count == 0) { Views.BooDialog.Info(this, Loc.T("No settings to import"), Loc.T("None of it can be used in BooSight."), extra); return; }
        if (!Views.BooDialog.Confirm(this, Loc.T("Apply these settings?"), Loc.T("You can change it later in Settings (Ctrl+,)."), Loc.T("Apply"), extra: extra)) return;
        bool themeChanged = next.Theme != settings.Current.Theme;
        settings.Save(next);
        if (themeChanged && next.Theme is { } theme) Themes.ThemeManager.Choose(theme);
    }
}
