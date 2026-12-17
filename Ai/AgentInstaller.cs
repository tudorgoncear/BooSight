using System.Diagnostics;
using System.IO;

namespace Boo.Ai;

/// <summary>An agent BooSight knows how to install and sign in with.</summary>
public sealed record KnownAgent(
    string Name,
    string Vendor,
    string Command,
    string? NpmPackage,
    string? InstallScript,
    string LoginArgs,
    string? CredentialsFile,
    string LoginNote);

/// <summary>
/// Installs agents and signs in to them without depending on any editor or anything else.
/// Everything uses each agent's official installer, in a visible terminal window,
/// so you can see what is running.
/// </summary>
public static class AgentInstaller
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static readonly IReadOnlyList<KnownAgent> All =
    [
        new(Loc.T("Claude Code"), Loc.T("Anthropic"), "claude", null,
            // Official native installer for Windows: puts claude.exe in ~/.local/bin, with no Node and no editor.
            "irm https://claude.ai/install.ps1 | iex",
            // «auth login» only signs in: it doesn't open a work session or ask whether you trust the folder.
            "auth login", Path.Combine(Home, ".claude", ".credentials.json"),
            Loc.T("Your browser opens so you can sign in with your Claude account. When it finishes, close this window.")),
        new(Loc.T("Codex"), "OpenAI · ChatGPT", "codex", "@openai/codex", null,
            "login", Path.Combine(Home, ".codex", "auth.json"),
            Loc.T("Choose “Sign in with ChatGPT” and sign in with your ChatGPT account.")),
        new(Loc.T("Gemini CLI"), Loc.T("Google"), "gemini", "@google/gemini-cli", null,
            "", Path.Combine(Home, ".gemini", "oauth_creds.json"),
            Loc.T("Choose “Login with Google” and sign in with your Google account.")),
        new(Loc.T("GitHub Copilot CLI"), "GitHub", "copilot", "@github/copilot", null,
            "", null,
            Loc.T("Type /login and follow the steps with your GitHub account (you need an active Copilot subscription).")),
        new(Loc.T("Qwen Code"), Loc.T("Alibaba"), "qwen", "@qwen-code/qwen-code", null,
            "", null,
            Loc.T("Choose the sign-in option it offers and follow the steps.")),
        new("OpenCode", "SST", "opencode", "opencode-ai", null,
            Loc.T("auth login"), null,
            Loc.T("Choose the provider (Anthropic, OpenAI…) and sign in or paste your key.")),
    ];

    public static string? Locate(KnownAgent a) =>
        a.Command == "claude" ? ClaudeCodeProvider.Locate() : GenericCliProvider.Resolve(a.Command);

    /// <summary>True/false when it can be told from its credentials; null if that agent doesn't let us see.</summary>
    public static bool? IsLoggedIn(KnownAgent a) => a.CredentialsFile is null ? null : File.Exists(a.CredentialsFile);

    /// <summary>Last time the agent saved its credentials (to detect a sign-in that just happened).</summary>
    public static DateTime? CredentialsWrittenAt(KnownAgent a) =>
        a.CredentialsFile is not null && File.Exists(a.CredentialsFile) ? File.GetLastWriteTimeUtc(a.CredentialsFile) : null;

    /// <summary>True if the Claude Code copy in use is the one from an editor extension (it depends on that editor).</summary>
    public static bool IsEditorCopy(string? path) =>
        path is not null && path.Contains(Path.DirectorySeparatorChar + "extensions" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static bool HasNpm => ProcessRunner.FindOnPath("npm") is not null;

    /// <summary>PowerShell script that installs the agent (installs Node.js with winget first if needed).</summary>
    public static string InstallScript(KnownAgent a)
    {
        if (a.InstallScript is not null) return a.InstallScript;

        var npm = Loc.F("npm install -g {0}", a.NpmPackage);
        if (HasNpm) return npm;
        return "Write-Host 'First installing Node.js (this agent needs it)…' -ForegroundColor Yellow; " +
               "winget install -e --id OpenJS.NodeJS.LTS --accept-source-agreements --accept-package-agreements; " +
               "$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User'); " +
               npm;
    }

    public static string LoginScript(KnownAgent a)
    {
        var exe = Locate(a) ?? a.Command;
        return $"Write-Host '{Ps(a.LoginNote)}' -ForegroundColor Yellow; Write-Host ''; & '{Ps(exe)}' {a.LoginArgs}".TrimEnd();
    }

    /// <summary>
    /// Opens a PowerShell window with the script and waits for the user to close it.
    /// Everything that happens is visible; BooSight never runs anything behind your back.
    /// </summary>
    public static async Task RunInTerminalAsync(string title, string script)
    {
        var full =
            $"$host.UI.RawUI.WindowTitle = 'BooSight · {Ps(title)}'; " +
            $"$env:Path = '{Ps(ProcessRunner.FreshPath())}'; " +
            $"Write-Host '> {Ps(script)}' -ForegroundColor DarkGray; Write-Host ''; " +
            $"{script}; " +
            $"Write-Host ''; Write-Host '{Services.PsQuote.Escape(Loc.T("Done. You can go back to BooSight."))}' -ForegroundColor Green; " +
            Loc.T("Read-Host 'Press Enter to close this window' | Out-Null");

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = false, // BooSight has no console: the child opens its own, visible
            WorkingDirectory = Home,
        };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", full })
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException(Loc.T("Couldn't open PowerShell."));
        await proc.WaitForExitAsync();
    }

    private static string Ps(string s) => Services.PsQuote.Escape(s);
}
