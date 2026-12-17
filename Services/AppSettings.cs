using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Boo.Services;

/// <summary>Settings editable from the Setup screen. Saved in %LocalAppData%\BooSight\settings.json.</summary>
public sealed class AppSettings
{
    public int Port { get; set; } = 5199;
    public string WhatToExplain { get; set; } = DefaultWhatToExplain;
    public string Rules { get; set; } = DefaultRules;

    /// <summary>Explanation detail level: "breve", "normal" or "completo" (how much it explains and how many tokens it spends).</summary>
    public string Detail { get; set; } = ExplanationDetail.Default;

    /// <summary>
    /// Whether subagents (the ones the AI starts for part of the work) also call explain_decision. Off by default:
    /// each one multiplied the cost, and the main agent already explains what they decided from their reports.
    /// </summary>
    public bool SubagentsExplain { get; set; }

    /// <summary>OpenAI-compatible APIs configured by the user (OpenAI, OpenRouter, DeepSeek…).</summary>
    public List<ApiEndpoint> ApiEndpoints { get; set; } = [];

    /// <summary>Command-line agents added by the user (Gemini CLI, Copilot CLI, Aider, OpenCode…).</summary>
    public List<CliAgent> CliAgents { get; set; } = [];

    /// <summary>Last folder opened in the code editor.</summary>
    public string? LastProjectFolder { get; set; }

    /// <summary>Last project viewed in the explanations list (reopened at startup).</summary>
    public string? LastViewedProject { get; set; }

    /// <summary>Interface theme: "tradicional", "oscuro" or "claro". Null = not chosen yet (asked on opening).</summary>
    public string? Theme { get; set; }

    /// <summary>Model chosen in the chat for Claude Code («opus», «sonnet»…). Null = your account's default.</summary>
    public string? ClaudeModel { get; set; }
    public string? CodexModel { get; set; }
    public Dictionary<string, List<string>> AgentModels { get; set; } = [];
    public Dictionary<string, string> SelectedAgentModels { get; set; } = [];

    /// <summary>The last BooSight version whose release notes you saw (later ones show as «New» on Home).</summary>
    public string? LastSeenVersion { get; set; }

    /// <summary>Show a Windows notification when a new explanation arrives.</summary>
    public bool SystemNotifications { get; set; } = true;

    /// <summary>The AI ticks off your tasks by itself when its work completes them (adds ~50 tokens + ~15 per task to each message).</summary>
    public bool AutoCompleteTasks { get; set; } = true;

    /// <summary>Editor chat width if you dragged it (null = automatic: 32% of the window, between 440 and 680).</summary>
    public double? ChatWidth { get; set; }

    /// <summary>Last view of BooSight's browser: desktop (fitted), laptop, monitor, tablet, phone. Defaults to monitor.</summary>
    public string BrowserDevice { get; set; } = "screen";

    /// <summary>Learning mode: the AI explains each new concept in one sentence and adds it to your glossary.</summary>
    public bool LearningMode { get; set; }

    /// <summary>iPad/iPhone simulated as the device (true) or just at its width.</summary>
    public bool BrowserEmulate { get; set; } = true;
    /// <summary>When the AI starts the application, open it in BooSight's browser without having to ask.</summary>
    public bool BrowserAutoOpen { get; set; } = true;

    /// <summary>Effort chosen in the chat («low», «medium», «high», «xhigh», «max»). Null = automatic.</summary>
    public string? Effort { get; set; }

    // ── Your habits: the editor the way you had it (can be imported from VS Code, Cursor or VSCodium) ──

    /// <summary>Editor font («Fira Code, Consolas»). Null = Cascadia Mono.</summary>
    public string? EditorFont { get; set; }
    public double? EditorFontSize { get; set; }
    public int TabSize { get; set; } = 4;
    public bool InsertSpaces { get; set; } = true;
    public bool WordWrap { get; set; }
    public bool ShowWhitespace { get; set; }
    public bool LineNumbers { get; set; } = true;
    /// <summary>Vertical lines at each indent level (to see what each «}» closes).</summary>
    public bool IndentGuides { get; set; } = true;
    /// <summary>Open files in passing (tree click, searches, chat) in a preview tab that gets replaced.</summary>
    public bool PreviewTabs { get; set; } = true;
    /// <summary>Interface language: «es», «en» or null (Windows'). Applies the next time BooSight opens.</summary>
    public string? Language { get; set; }
    /// <summary>Edit with Vim keys (normal, insert, visual…).</summary>
    public bool VimMode { get; set; }
    /// <summary>In Vim, copy and paste with the Windows clipboard.</summary>
    public bool VimSystemClipboard { get; set; }
    /// <summary>The built-in terminal: «pwsh», «powershell», «cmd», «gitbash» or «wsl». Null = PowerShell.</summary>
    public string? TerminalShell { get; set; }
    /// <summary>Custom shortcuts: «ctrl+shift+d» → palette command id («boo.terminal»…).</summary>
    public Dictionary<string, string> KeyBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>«Run»: what you chose in each folder (project path → target id).</summary>
    public Dictionary<string, string> RunTargets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Breakpoints of each project: «path|line» or «path|line|condition».</summary>
    public Dictionary<string, List<string>> Breakpoints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The «Run» section of the side panel, collapsed.</summary>
    public bool RunSectionFolded { get; set; }
    /// <summary>Ctrl+S formats the file before saving it.</summary>
    public bool FormatOnSave { get; set; }

    /// <summary>
    /// Consent (official version only, it's what the extension sends): the daily usage count and crash reports.
    /// Null = not asked yet, and then nothing is sent. Asked once (<see cref="DiagnosticsConsent"/>); changed in Settings › About.
    /// </summary>
    public bool? SendUsage { get; set; }
    public bool? SendCrashReports { get; set; }

    /// <summary>When saving a .razor or .cs (or when the AI changes them), build the project in the background and underline its errors.</summary>
    public bool CheckOnSave { get; set; } = true;
    /// <summary>The AI you used last time: the one selected when opening a new project.</summary>
    public string? FavoriteProvider { get; set; }
    /// <summary>Most recently used in the command palette (Ctrl+K), shown first.</summary>
    public List<string> PaletteRecent { get; set; } = [];

    /// <summary>Copy to modify and save without losing the fields that aren't touched.</summary>
    public AppSettings Copy() => (AppSettings)MemberwiseClone();

    public const string DefaultWhatToExplain =
        """
        - Architecture decisions: layers, patterns, folder structure and how the pieces communicate.
        - Every new library or dependency: why that one and not another.
        - Data models and database changes (tables, columns, indexes, migrations, SQL scripts).
        - Non-trivial pieces of code: algorithms, async/concurrency, error handling, caching, transactions.
        - Security decisions: authentication, authorisation, input validation, secrets.
        - Performance decisions.
        - Refactors or changes of approach, and why the previous approach didn't work.
        - Configuration and infrastructure: dependency injection, appsettings, deployment.
        """;

    public const string DefaultRules =
        """
        1. Call explain_decision right after writing each decision's code, before moving on to the next.
        2. Explain the WHY, not just the what: what problem there was, what alternatives you considered and why you ruled them out.
        3. Pass the paths of the files touched; the code snippet, only if the detail level asks for it.
        4. Write in English, clearly, as to a colleague who wants to learn. No filler or marketing phrases.
        5. If you use a pattern or concept (e.g. Repository, CQRS, IDbContextFactory, Result<T>), briefly explain what it is and why it fits here.
        6. Don't explain trivial changes (renames, typos, formatting).
        7. If the BooSight server doesn't answer, keep working normally.
        """;

    // Rules from earlier versions that clashed with the detail level and caused too many calls.
    private static readonly System.Text.RegularExpressions.Regex OldOneCallRule =
        new(@"^\s*\d+\.\s*Una llamada por decisión\. No agrupes varias decisiones en una sola explicación\.\s*$", System.Text.RegularExpressions.RegexOptions.Multiline);
    private static readonly System.Text.RegularExpressions.Regex OldQuestionsRule =
        new(@"^\s*\d+\.\s*Al empezar y al terminar cada tarea llama a get_pending_questions[^\n]*$", System.Text.RegularExpressions.RegexOptions.Multiline);
    private const string OldSnippetRule = "Include the key code snippet (not whole files, ~40 lines max) and the paths of the files touched.";
    private const string NewSnippetRule = "Pass the paths of the files touched; the code snippet, only if the detail level asks for it.";

    /// <summary>
    /// Rules saved with an earlier version: the ones that contradicted the detail level (one call per
    /// decision, ~40 lines of code, get_pending_questions at start and end) are removed and the rest renumbered. What
    /// you wrote stays the same.
    /// </summary>
    public static string MigrateRules(string rules)
    {
        var text = rules.Replace("\r\n", "\n");
        var changed = OldOneCallRule.IsMatch(text) || OldQuestionsRule.IsMatch(text) || text.Contains(OldSnippetRule);
        if (!changed) return rules;
        text = OldOneCallRule.Replace(text, "\u0001");
        text = OldQuestionsRule.Replace(text, "\u0001");
        text = text.Replace(OldSnippetRule, NewSnippetRule);
        var lines = text.Split('\n').Where(l => l != "\u0001").ToList();
        int n = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            var m = System.Text.RegularExpressions.Regex.Match(lines[i], @"^(\s*)\d+\.(\s.*)$");
            if (m.Success) lines[i] = $"{m.Groups[1].Value}{++n}.{m.Groups[2].Value}";
        }
        return string.Join("\n", lines);
    }
}

/// <summary>An OpenAI-compatible API. The key is stored encrypted with the Windows account (DPAPI).</summary>
public sealed class ApiEndpoint
{
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string? ApiKeyProtected { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? ApiKey
    {
        get => Secrets.Unprotect(ApiKeyProtected);
        set => ApiKeyProtected = Secrets.Protect(value);
    }
}

/// <summary>
/// Any agent used from the terminal. The arguments are a template:
///   {prompt}     → the message as one argument
///   {promptfile} → path to a temporary file with the message
///   {modo}       → the arguments of the chosen permission mode (Edit / Read only / Everything)
/// If the template has neither {prompt} nor {promptfile}, the message is sent through standard input.
/// </summary>
public sealed class CliAgent
{
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string Arguments { get; set; } = "{modo}";
    public string? ModelFlag { get; set; }
    public string Models { get; set; } = "";
    public string EditArgs { get; set; } = "";
    public string ReadOnlyArgs { get; set; } = "";
    public string FullArgs { get; set; } = "";
}

/// <summary>DPAPI: only your Windows user on this PC can decrypt the keys.</summary>
public static class Secrets
{
    private static readonly byte[] Entropy = "Boo.ApiKeys.v1"u8.ToArray();

    public static string? Protect(string? plain) =>
        string.IsNullOrEmpty(plain) ? null
        : Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes(plain), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    public static string? Unprotect(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher)) return null;
        try
        {
            return System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                Convert.FromBase64String(cipher), Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _file;

    public SettingsStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _file = Path.Combine(dataDirectory, "settings.json");
    }

    /// <summary>True if it's the first time the app is opened (no saved settings).</summary>
    public bool IsFirstRun => !File.Exists(_file);

    public AppSettings Current { get; private set; } = new();

    public event Action? Changed;

    public void Load()
    {
        if (!File.Exists(_file)) return;
        try
        {
            Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file), Json)
                ?? throw new JsonException("The settings are empty.");
            Current.ApiEndpoints ??= [];
            Current.CliAgents ??= [];
            Current.AgentModels ??= [];
            Current.SelectedAgentModels ??= [];
            Current.PaletteRecent ??= [];
            Current.KeyBindings = RestoreComparer(Current.KeyBindings);
            Current.RunTargets = RestoreComparer(Current.RunTargets);
            Current.Breakpoints = RestoreComparer(Current.Breakpoints);
            Current.Rules = AppSettings.MigrateRules(Current.Rules ?? AppSettings.DefaultRules);
        }
        catch (JsonException ex)
        {
            // Corrupt (a power cut, a hand edit): a copy is saved first, so your API keys aren't lost.
            Current = new();
            try { File.Copy(_file, $"{_file}.corrupto-{DateTime.Now:yyyyMMdd-HHmmss-fff}"); }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
            {
                _readOnly = true;
                Troubles.Report(Doctor.Failed(Loc.T("The damaged settings file couldn't be copied. The original will be kept without saving changes."), copyError));
                return;
            }
            Troubles.Report(new Trouble("settings-corrupt", Loc.T("Your settings were damaged and BooSight started with the defaults; there's a copy next to settings.json."))
                { Detail = $"{_file}\n{ex.Message}" });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked (antivirus, OneDrive…): start with the defaults but don't save over it, so yours aren't lost.
            Current = new();
            _readOnly = true;
            Troubles.Report(new Trouble("settings-locked", Loc.T("Your settings couldn't be read (another program has them locked): changes won't be saved this time."))
                { Detail = $"{_file}\n{ex.Message}" });
        }
    }

    private static Dictionary<string, T> RestoreComparer<T>(Dictionary<string, T>? values)
    {
        var restored = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        if (values != null)
            foreach (var (key, value) in values)
                if (value is not null) restored[key] = value;
        return restored;
    }

    private bool _readOnly;

    public void Save(AppSettings settings)
    {
        Current = settings;
        if (!_readOnly)
        {
            try
            {
                var tmp = _file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
                File.Move(tmp, _file, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The change applies for this session; say it wasn't saved (instead of closing the app).
                Troubles.Report(Doctor.Failed(Loc.T("Your settings weren't saved"), ex));
            }
        }
        Changed?.Invoke();
    }
}
