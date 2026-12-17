using System.IO;
using System.Text.Json;

namespace Boo.Services;

/// <summary>
/// Brings into BooSight what you already had in VS Code (or Cursor, VSCodium, Windsurf): editor font and size, tabs,
/// word wrap, light or dark theme, your terminal, your shortcuts and, if you use the Vim extension, Vim mode.
/// It only reads their files; it doesn't change them.
/// </summary>
public static class VsCodeImport
{
    public sealed record Source(string Name, string UserDir, string ExtensionsDir);

    private static readonly JsonDocumentOptions Jsonc = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The installed VS Code family editors, most recently used first.</summary>
    public static IReadOnlyList<Source> Find()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var all = new[]
        {
            new Source(Loc.T("VS Code"), Path.Combine(appData, "Code", "User"), Path.Combine(home, ".vscode", "extensions")),
            new Source(Loc.T("VS Code Insiders"), Path.Combine(appData, "Code - Insiders", "User"), Path.Combine(home, ".vscode-insiders", "extensions")),
            new Source(Loc.T("Cursor"), Path.Combine(appData, "Cursor", "User"), Path.Combine(home, ".cursor", "extensions")),
            new Source("VSCodium", Path.Combine(appData, "VSCodium", "User"), Path.Combine(home, ".vscode-oss", "extensions")),
            new Source(Loc.T("Windsurf"), Path.Combine(appData, "Windsurf", "User"), Path.Combine(home, ".windsurf", "extensions")),
        };
        return all.Where(s => File.Exists(Path.Combine(s.UserDir, "settings.json")) || File.Exists(Path.Combine(s.UserDir, "keybindings.json")))
            .OrderByDescending(s => LastWrite(s.UserDir))
            .ToList();
    }

    private static DateTime LastWrite(string dir)
    {
        var files = new[] { "settings.json", "keybindings.json" }.Select(f => Path.Combine(dir, f)).Where(File.Exists).ToList();
        return files.Count == 0 ? DateTime.MinValue : files.Max(File.GetLastWriteTimeUtc);
    }

    /// <summary>
    /// Reads <paramref name="source"/>'s settings and applies them to a copy of <paramref name="current"/>.
    /// Returns the new settings and, in words, what was imported (and what couldn't be).
    /// </summary>
    public static (AppSettings Settings, List<string> Done, List<string> Skipped) Apply(Source source, AppSettings current)
    {
        var s = current.Copy();
        s.KeyBindings = new Dictionary<string, string>(current.KeyBindings, StringComparer.OrdinalIgnoreCase);
        var done = new List<string>();
        var skipped = new List<string>();

        var settingsFile = Path.Combine(source.UserDir, "settings.json");
        if (File.Exists(settingsFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsFile), Jsonc);
                var r = doc.RootElement;

                if (Str(r, "editor.fontFamily") is { Length: > 0 } font)
                {
                    // «'Fira Code', Consolas, monospace» → «Fira Code, Consolas, Cascadia Mono» (WPF uses the first one you have)
                    var fonts = font.Split(',').Select(f => f.Trim().Trim('\'', '"')).Where(f => f.Length > 0 && f != "monospace").ToList();
                    if (fonts.Count > 0) { s.EditorFont = string.Join(", ", fonts.Append("Cascadia Mono").Distinct()); done.Add(Loc.F("Editor font: {0}", fonts[0])); }
                }
                if (Num(r, "editor.fontSize") is double size && size >= 8 && size <= 40) { s.EditorFontSize = size; done.Add(Loc.F("Font size: {0:0.#}", size)); }
                if (Num(r, "editor.tabSize") is double tab && tab >= 1 && tab <= 16) { s.TabSize = (int)tab; done.Add(Loc.F("Tab size: {0} spaces", (int)tab)); }
                if (Bool(r, "editor.insertSpaces") is { } spaces) { s.InsertSpaces = spaces; done.Add(spaces ? Loc.T("Tab inserts spaces") : Loc.T("Tab inserts tabs")); }
                if (Str(r, "editor.wordWrap") is { } wrap) { s.WordWrap = wrap != "off"; done.Add(s.WordWrap ? Loc.T("Word wrap on") : Loc.T("No word wrap")); }
                if (Str(r, "editor.renderWhitespace") is { } ws) { s.ShowWhitespace = ws is "all" or "boundary" or "trailing"; if (s.ShowWhitespace) done.Add(Loc.T("Show spaces and tabs")); }
                if (Str(r, "editor.lineNumbers") is { } ln) { s.LineNumbers = ln != "off"; if (!s.LineNumbers) done.Add(Loc.T("No line numbers")); }

                if (Str(r, "workbench.colorTheme") is { Length: > 0 } theme)
                {
                    var light = theme.Contains("Light", StringComparison.OrdinalIgnoreCase) || theme.Contains("Solarized Light", StringComparison.OrdinalIgnoreCase);
                    s.Theme = light ? "claro" : "oscuro";
                    done.Add(Loc.F("Theme: {0} (you had “{1}”)", (light ? Loc.T("light") : Loc.T("dark")), theme));
                }

                if (Str(r, "terminal.integrated.defaultProfile.windows") is { Length: > 0 } profile)
                {
                    var id = profile.Contains("Git Bash", StringComparison.OrdinalIgnoreCase) ? "gitbash"
                        : profile.Contains("Command Prompt", StringComparison.OrdinalIgnoreCase) || profile.Equals("cmd", StringComparison.OrdinalIgnoreCase) ? "cmd"
                        : profile.Contains("WSL", StringComparison.OrdinalIgnoreCase) || profile.Contains("Ubuntu", StringComparison.OrdinalIgnoreCase) || profile.Contains("Debian", StringComparison.OrdinalIgnoreCase) ? "wsl"
                        : profile.Contains("PowerShell", StringComparison.OrdinalIgnoreCase) ? "pwsh" : null;
                    if (id is not null && Habits.Shells().FirstOrDefault(x => x.Id == id || (id == "pwsh" && x.Id == "powershell")) is { } shell)
                    { s.TerminalShell = shell.Id; done.Add(Loc.F("Terminal: {0}", shell.Name)); }
                    else skipped.Add(Loc.F("Terminal “{0}”: it isn't installed here or BooSight doesn't know how to open it yet", profile));
                }

                if (Bool(r, "vim.useSystemClipboard") is { } clip) s.VimSystemClipboard = clip;
            }
            catch (JsonException ex) { skipped.Add(Loc.F("settings.json couldn't be read ({0})", ex.Message)); }
        }

        // Vim: if you have the extension installed, you use it.
        if (Directory.Exists(source.ExtensionsDir) &&
            Directory.EnumerateDirectories(source.ExtensionsDir, "vscodevim.vim-*").Any())
        {
            s.VimMode = true;
            done.Add(Loc.T("Vim mode (you have the Vim extension)") + (s.VimSystemClipboard ? Loc.T(", with the Windows clipboard") : ""));
        }

        var keysFile = Path.Combine(source.UserDir, "keybindings.json");
        if (File.Exists(keysFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(keysFile), Jsonc);
                int ok = 0;
                var unknown = new List<string>();
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var b in doc.RootElement.EnumerateArray())
                    {
                        var command = Str(b, "command");
                        var key = Str(b, "key");
                        if (command is null || key is null || command.StartsWith('-')) continue; // «-command» removes a shortcut: not applicable
                        if (Keymap.Normalize(key) is not { } gesture) { unknown.Add(Loc.F("{0} (two-key chord)", key)); continue; }
                        if (Keymap.FromVsCode(command) is { } id) { s.KeyBindings[gesture] = id; ok++; }
                        else unknown.Add($"{key} → {command}");
                    }
                if (ok > 0) done.Add(ok == 1 ? Loc.T("1 of your shortcuts") : Loc.F("{0} of your shortcuts", ok));
                if (unknown.Count > 0) skipped.Add(Loc.F("{0} shortcuts with no equivalent in BooSight: ", unknown.Count) + string.Join(", ", unknown.Take(6)) + (unknown.Count > 6 ? Loc.T("…") : ""));
            }
            catch (JsonException ex) { skipped.Add(Loc.F("keybindings.json couldn't be read ({0})", ex.Message)); }
        }

        // VS Code's standard shortcuts, even if you haven't changed them.
        s.KeyBindings.TryAdd("ctrl+shift+p", "boo.palette");
        s.KeyBindings.TryAdd("f1", "boo.palette");
        s.KeyBindings.TryAdd("ctrl+b", "boo.toggleTree");
        s.KeyBindings.TryAdd("ctrl+shift+e", "boo.findFile");

        if (done.Count == 0) skipped.Insert(0, Loc.T("Nothing was different from BooSight's defaults."));
        return (s, done, skipped);
    }

    private static JsonElement? Get(JsonElement r, string name) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var v) ? v : null;

    private static string? Str(JsonElement r, string name) => Get(r, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static double? Num(JsonElement r, string name) => Get(r, name) is { ValueKind: JsonValueKind.Number } v ? v.GetDouble() : null;
    private static bool? Bool(JsonElement r, string name) => Get(r, name) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : null;
}
