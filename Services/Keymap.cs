using System.Windows.Input;

namespace Boo.Services;

/// <summary>
/// Keyboard shortcuts as text («ctrl+shift+p») and your own (AppSettings.KeyBindings), which win over
/// BooSight's. Those imported from VS Code are mapped to palette commands with <see cref="FromVsCode"/>.
/// </summary>
public static class Keymap
{
    /// <summary>«ctrl+shift+p», «alt+f1», «f5»… (lowercase, modifiers in VS Code's order).</summary>
    public static string? Gesture(Key key, ModifierKeys mods)
    {
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin or Key.System or Key.None) return null;
        var name = KeyName(key);
        if (name is null) return null;
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("ctrl");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("shift");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("alt");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("meta");
        parts.Add(name);
        return string.Join('+', parts);
    }

    private static string? KeyName(Key key) => key switch
    {
        >= Key.A and <= Key.Z => ((char)('a' + (key - Key.A))).ToString(),
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.F1 and <= Key.F24 => "f" + (key - Key.F1 + 1),
        >= Key.NumPad0 and <= Key.NumPad9 => "numpad" + (key - Key.NumPad0),
        Key.Oem3 => "`", Key.OemMinus => "-", Key.OemPlus => "=", Key.OemComma => ",", Key.OemPeriod => ".",
        Key.Oem2 => "/", Key.Divide => "numpad/", Key.Oem1 => ";", Key.Oem7 => "'", Key.OemOpenBrackets => "[", Key.Oem6 => "]", Key.Oem5 => "\\",
        Key.Enter => "enter", Key.Tab => "tab", Key.Space => "space", Key.Back => "backspace", Key.Delete => "delete",
        Key.Escape => "escape", Key.Up => "up", Key.Down => "down", Key.Left => "left", Key.Right => "right",
        Key.Home => "home", Key.End => "end", Key.PageUp => "pageup", Key.PageDown => "pagedown", Key.Insert => "insert",
        _ => null,
    };

    /// <summary>As displayed: «ctrl+shift+p» → «Ctrl+Shift+P».</summary>
    public static string Pretty(string gesture) => string.Join('+', gesture.Split('+').Select(p => p switch
    {
        "ctrl" => Loc.T("Ctrl"), "shift" => Loc.T("Shift"), "alt" => Loc.T("Alt"), "meta" => Loc.T("Win"), "`" => Loc.T("`"),
        "enter" => Loc.T("Enter"), "escape" => Loc.T("Esc"), "space" => Loc.T("Space"), "backspace" => Loc.T("Backspace"), "delete" => Loc.T("Del"),
        "up" => "↑", "down" => "↓", "left" => "←", "right" => "→", "pageup" => Loc.T("PgUp"), "pagedown" => Loc.T("PgDn"),
        _ when p.StartsWith('f') && p.Length > 1 && char.IsDigit(p[1]) => p.ToUpperInvariant(),
        _ => p.ToUpperInvariant(),
    }));

    /// <summary>Normalises a hand-written or VS Code shortcut («Ctrl+Shift+P» → «ctrl+shift+p»). Null if it's a chord («ctrl+k ctrl+s»).</summary>
    public static string? Normalize(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Trim().Contains(' ')) return null;
        var parts = key.Trim().ToLowerInvariant().Split('+', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0) return null;
        var main = parts[^1];
        var mods = parts.Take(parts.Count - 1).Select(m => m == "cmd" || m == "win" ? "meta" : m).ToHashSet();
        var order = new[] { "ctrl", "shift", "alt", "meta" }.Where(mods.Contains);
        return string.Join('+', order.Append(main));
    }

    /// <summary>The palette command that corresponds to a VS Code one (those BooSight can do).</summary>
    public static string? FromVsCode(string command) => command switch
    {
        "workbench.action.showCommands" => "boo.palette",
        "actions.find" => "boo.find",
        "workbench.action.findInFiles" or "workbench.view.search" => "boo.searchProject",
        "workbench.action.quickOpen" => "boo.findFile",
        "workbench.action.files.save" => "boo.save",
        "workbench.action.files.saveAll" => "boo.saveAll",
        "workbench.action.closeActiveEditor" => "boo.closeTab",
        "workbench.action.terminal.toggleTerminal" => "boo.terminal",
        "workbench.action.terminal.new" => "boo.newTerminal",
        "workbench.action.files.openFolder" or "workbench.action.openRecent" => "boo.openProject",
        "workbench.action.toggleZenMode" => "boo.focus",
        "workbench.action.showAllEditors" or "workbench.action.quickOpenPreviousRecentlyUsedEditorInGroup" => "boo.openEditors",
        "markdown.showPreview" or "markdown.showPreviewToSide" => "boo.mdPreview",
        "workbench.action.chat.open" or "workbench.panel.chat.view.copilot.focus" or "aichat.newchataction"
            or "workbench.action.chat.newChat" => "boo.focusChat",
        "workbench.action.selectTheme" => "boo.themes",
        "git.openChange" or "workbench.view.scm" => "boo.changes",
        "workbench.action.tasks.runTask" => "boo.tasks",
        "editor.action.inlineSuggest.trigger" or "editor.action.triggerSuggest" => null, // Ctrl+Space already does it
        "workbench.action.newWindow" => "boo.openProject",
        "simpleBrowser.show" or "workbench.action.browser.open" => "boo.browser",
        "workbench.action.reloadWindow" => "boo.reloadTree",
        _ => null,
    };
}
