using System.Diagnostics;
using System.IO;
using Boo.Ai;

namespace Boo.Services;

/// <summary>
/// What you already use outside BooSight and BooSight respects: your terminal (PowerShell, cmd, Git Bash, WSL), your git and its programs
/// (GitHub Desktop, Fork, lazygit…) and your usual editor to open the file at the same line.
/// BooSight changes nothing in their configuration: it starts them as they are, with your profile, your aliases and your credentials.
/// </summary>
public static class Habits
{
    public sealed record Shell(string Id, string Name, string Exe);

    /// <summary>The terminals installed on this PC, in order of preference.</summary>
    public static IReadOnlyList<Shell> Shells()
    {
        var list = new List<Shell>();
        if (ProcessRunner.FindOnPath("pwsh") is { } pwsh) list.Add(new("pwsh", "PowerShell 7", pwsh));
        list.Add(new("powershell", Loc.T("Windows PowerShell"), "powershell.exe"));
        list.Add(new("cmd", Loc.T("Command Prompt (cmd)"), "cmd.exe"));
        if (GitBash() is { } bash) list.Add(new("gitbash", Loc.T("Git Bash"), bash));
        var wsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        if (File.Exists(wsl)) list.Add(new("wsl", Loc.T("WSL (Linux)"), wsl));
        return list;
    }

    /// <summary>The chosen one, or the first available if it's no longer installed.</summary>
    public static Shell ShellFor(string? id) =>
        Shells().FirstOrDefault(s => s.Id == id) ?? Shells()[0];

    private static string? GitBash()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") })
        {
            var p = Path.Combine(root, "Git", "bin", "bash.exe");
            if (File.Exists(p)) return p;
        }
        // Next to the git.exe on the PATH (…\Git\cmd\git.exe → …\Git\bin\bash.exe)
        if (ProcessRunner.FindOnPath("git") is { } git && Path.GetDirectoryName(Path.GetDirectoryName(git)) is { } gitRoot)
        {
            var p = Path.Combine(gitRoot, "bin", "bash.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// The command line the terminal starts with in <paramref name="dir"/>. <paramref name="run"/>: a command
    /// run right after opening (git status…); the terminal stays open afterwards.
    /// </summary>
    public static string CommandLine(Shell shell, string dir, string? run = null)
    {
        switch (shell.Id)
        {
            case "cmd":
                return $"cmd.exe /K cd /d \"{dir}\"{(run is null ? "" : " && " + run)}";
            case "gitbash":
            {
                var posix = ToPosix(dir).Replace("'", "'\\''");
                var then = run is null ? "" : run.Replace("\"", "\\\"") + "; ";
                return $"\"{shell.Exe}\" --login -i -c \"cd '{posix}'; {then}exec bash --login -i\"";
            }
            case "wsl":
                return $"\"{shell.Exe}\" --cd \"{dir}\"" + (run is null ? "" : $" -e bash -lc \"{run.Replace("\"", "\\\"")}; exec bash -l\"");
            default: // PowerShell 7 o Windows PowerShell
            {
                var cd = $"Set-Location -LiteralPath '{PsQuote.Escape(dir)}'";
                return $"\"{shell.Exe}\" -NoLogo -NoExit -Command \"{cd}{(run is null ? "" : "; " + run.Replace("\"", "\\\""))}\"";
            }
        }
    }

    /// <summary>C:\Users\Ana\web → /c/Users/Ana/web (as Git Bash understands it).</summary>
    private static string ToPosix(string path) =>
        path.Length >= 2 && path[1] == ':' ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/') : path.Replace('\\', '/');

    // ───────────── Your git and your programs ─────────────

    /// <summary>A program of yours BooSight can open with the project or the file.</summary>
    public sealed record Tool(string Id, string Name, string Kind, Func<string, string?, int?, ProcessStartInfo?> Start);

    /// <summary>
    /// Editors (to open the file at the same line) and installed git programs. Terminal ones (lazygit, tig)
    /// don't go here: they open in the built-in terminal.
    /// </summary>
    public static IReadOnlyList<Tool> Tools()
    {
        var list = new List<Tool>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // Editors with «-g file:line»
        foreach (var (id, name) in new[] { ("code", Loc.T("VS Code")), ("cursor", Loc.T("Cursor")), ("windsurf", Loc.T("Windsurf")), ("codium", "VSCodium"), ("zed", Loc.T("Zed")) })
            if (ProcessRunner.FindOnPath(id) is { } exe)
                list.Add(new(id, name, "editor", (root, file, line) =>
                    Cmd(exe, file is null ? $"\"{root}\"" : $"\"{root}\" -g \"{file}:{line ?? 1}\"")));

        // Visual Studio, Rider: the folder (or the file)
        if ((ProcessRunner.FindOnPath("rider64") ?? ProcessRunner.FindOnPath("rider")) is { } rider)
            list.Add(new("rider", Loc.T("Rider"), "editor", (root, file, line) =>
                Cmd(rider, file is null ? $"\"{root}\"" : $"--line {line ?? 1} \"{file}\"")));
        if (ProcessRunner.FindOnPath("notepad++") is { } npp)
            list.Add(new("notepad++", "Notepad++", "editor", (root, file, line) =>
                file is null ? null : Cmd(npp, $"-n{line ?? 1} \"{file}\"")));

        // Git programs
        var desktop = Path.Combine(local, "GitHubDesktop", "GitHubDesktop.exe");
        if (File.Exists(desktop)) list.Add(new("githubdesktop", Loc.T("GitHub Desktop"), "git", (root, _, _) => Cmd(desktop, $"\"{root}\"")));
        var fork = Path.Combine(local, "Fork", "Fork.exe");
        if (File.Exists(fork)) list.Add(new("fork", Loc.T("Fork"), "git", (root, _, _) => Cmd(fork, $"\"{root}\"")));
        var kraken = Path.Combine(local, "gitkraken", "gitkraken.exe");
        if (File.Exists(kraken)) list.Add(new("gitkraken", "GitKraken", "git", (root, _, _) => Cmd(kraken, $"-p \"{root}\"")));
        if (ProcessRunner.FindOnPath("gitk") is { } gitk) list.Add(new("gitk", "gitk", "git", (root, _, _) => Cmd(gitk, "--all", root)));

        // Windows Terminal: the project folder in your usual terminal, outside BooSight
        if (ProcessRunner.FindOnPath("wt") is { } wt)
            list.Add(new("wt", Loc.T("Windows Terminal"), "terminal", (root, _, _) => Cmd(wt, $"-d \"{root}\"")));
        return list;
    }

    /// <summary>Git programs that live in the terminal: they open in the built-in one.</summary>
    public static IReadOnlyList<(string Command, string Name)> TerminalGitTools() =>
        new[] { ("lazygit", "lazygit"), ("tig", "tig"), ("gitui", "gitui") }
            .Where(t => ProcessRunner.FindOnPath(t.Item1) is not null).ToList();

    /// <summary>.cmd files (code.cmd, cursor.cmd…) go through cmd /c without a window; .exe files, directly.</summary>
    private static ProcessStartInfo Cmd(string exe, string args, string? cwd = null)
    {
        bool script = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        return script
            ? new("cmd.exe", $"/c \"\"{exe}\" {args}\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = cwd ?? "" }
            : new(exe, args) { UseShellExecute = false, WorkingDirectory = cwd ?? "" };
    }
}
