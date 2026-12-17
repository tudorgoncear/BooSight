using System.Collections.ObjectModel;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Boo.Ai;

namespace Boo.Workspace;

/// <summary>A step in an agent's card: what it did or said, and when.</summary>
public sealed record AgentStep(string Time, string Text, bool IsText, bool IsError);

/// <summary>
/// A line in the communication thread: who (and to whom, if it's a task or a report), what and when.
/// Kind: «task», «report», «action», «text», «error», «end».
/// </summary>
public sealed record AgentFeedItem(string Time, string From, Brush FromColor, string? To, Brush? ToColor, string Text, string Kind)
{
    public bool IsHandoff => To is not null;
    public string Arrow => To is null ? "" : "  →  ";
    public string ToName => To ?? "";
    public bool IsText => Kind == "text";
    public bool IsError => Kind == "error";
}

/// <summary>An agent of the turn: the main one or a subagent it started, with what it's doing and what it spends.</summary>
public sealed partial class AgentRun : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Kind { get; init; }
    public bool IsMain { get; init; }
    public required Brush Color { get; init; }
    /// <summary>The task it received (from the user, if it's the main one; from the main one, if it's a subagent).</summary>
    public string Prompt { get; init; } = "";
    public string PromptFrom => IsMain ? Loc.T("Your message") : Loc.T("Task from the main agent");
    public DateTime Started { get; init; } = DateTime.Now;

    public ObservableCollection<AgentStep> Steps { get; } = [];

    [ObservableProperty] public partial string Status { get; set; } = "working"; // working | done | failed (style keys)
    [ObservableProperty] public partial string CurrentAction { get; set; } = Loc.T("Starting…");
    [ObservableProperty] public partial int ActionCount { get; set; }
    [ObservableProperty] public partial string? Report { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    /// <summary>Started in the background: keeps working even if the turn ends; its report arrives later.</summary>
    [ObservableProperty] public partial bool IsBackground { get; set; }
    /// <summary>New tokens it read (what it didn't already have cached).</summary>
    [ObservableProperty] public partial long TokensNew { get; set; }
    /// <summary>What it re-read from its cache, summed over each step (cheap: ~10% of the price).</summary>
    [ObservableProperty] public partial long TokensCached { get; set; }
    [ObservableProperty] public partial long TokensWritten { get; set; }
    [ObservableProperty] public partial string ElapsedText { get; set; } = "0 s";

    public DateTime? Ended { get; private set; }
    public bool IsWorking => Status == "working";
    /// <summary>What is shown (Status is the key for the styles and isn't translated).</summary>
    public string StatusText => Status switch { "working" => Loc.T("working"), "done" => Loc.T("done"), _ => Loc.T("failed") };
    public bool HasReport => !string.IsNullOrWhiteSpace(Report);
    public string TokensText => TokensNew + TokensWritten + TokensCached == 0 ? Loc.T("no token data")
        : Loc.F("{0} new · {1} written", ClaudeCodeProvider.Tokens(TokensNew), ClaudeCodeProvider.Tokens(TokensWritten));
    public string ActionsText => ActionCount == 1 ? Loc.T("1 action") : Loc.F("{0} actions", ActionCount);

    partial void OnStatusChanged(string value) { OnPropertyChanged(nameof(IsWorking)); OnPropertyChanged(nameof(StatusText)); }
    partial void OnReportChanged(string? value) => OnPropertyChanged(nameof(HasReport));
    partial void OnTokensNewChanged(long value) => OnPropertyChanged(nameof(TokensText));
    partial void OnTokensCachedChanged(long value) => OnPropertyChanged(nameof(TokensText));
    partial void OnTokensWrittenChanged(long value) => OnPropertyChanged(nameof(TokensText));
    partial void OnActionCountChanged(int value) => OnPropertyChanged(nameof(ActionsText));

    public void Finish(string status)
    {
        Status = status;
        Ended = DateTime.Now;
        Tick();
    }

    public void Tick()
    {
        var t = (Ended ?? DateTime.Now) - Started;
        ElapsedText = t.TotalSeconds < 60 ? $"{t.TotalSeconds:0} s" : Loc.F("{0} min {1} s", (int)t.TotalMinutes, t.Seconds);
    }
}

/// <summary>
/// What happens inside an AI turn, for the «Agents» tab and the chat's tokens. Works the same with
/// any AI: what the main agent says and does arrives as TextEvent/ActivityEvent; subagents (if the AI
/// starts them, like Claude Code) with their own events; tokens with UsageEvent if the AI provides them.
/// </summary>
public sealed partial class AgentMonitor : ObservableObject
{
    private const int MaxFeed = 3000;
    private const int MaxSteps = 1500;

    // One colour per agent (the main one, BooSight's yellow); readable in light and dark themes.
    private static readonly Brush[] Palette =
    [
        Frozen(0xE8, 0xB8, 0x2A), Frozen(0x4E, 0x9C, 0xF0), Frozen(0x3C, 0xB3, 0x7A), Frozen(0xB0, 0x7C, 0xF0),
        Frozen(0xF0, 0x8A, 0x4B), Frozen(0x2F, 0xB8, 0xB8), Frozen(0xE0, 0x6C, 0x9F), Frozen(0x9A, 0xA8, 0x3A),
    ];

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush YouColor = Frozen(0x9A, 0x9A, 0xA6);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<string, AgentRun> _byId = [];
    private AgentRun? _main;

    public ObservableCollection<AgentRun> Agents { get; } = [];
    public ObservableCollection<AgentFeedItem> Feed { get; } = [];

    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial string ProviderName { get; set; } = "";
    /// <summary>Size of the conversation in the main agent's last call.</summary>
    [ObservableProperty] public partial long ContextSize { get; set; }
    /// <summary>How much fits in the model's memory, if the AI says (0 = unknown).</summary>
    [ObservableProperty] public partial long ContextWindow { get; set; }
    /// <summary>New tokens read over the whole turn (what wasn't already cached).</summary>
    [ObservableProperty] public partial long TokensNew { get; set; }
    /// <summary>What was re-read from cache at each step, summed. It comes out high (each step rereads the conversation) but it's cheap.</summary>
    [ObservableProperty] public partial long TokensCached { get; set; }
    [ObservableProperty] public partial long TokensWritten { get; set; }
    [ObservableProperty] public partial bool HasTokens { get; set; }
    [ObservableProperty] public partial int WorkingCount { get; set; }
    [ObservableProperty] public partial string TurnLabel { get; set; } = Loc.T("No AI has worked in this window yet.");

    /// <summary>«45.2k tokens read · 1.2k written» (empty if the AI doesn't report its tokens).</summary>
    public string TokensText => !HasTokens ? ""
        : (ContextSize > 0 ? Loc.F("context {0} · ", ClaudeCodeProvider.Tokens(ContextSize)) : "") +
          Loc.F("{0} new · {1} written", ClaudeCodeProvider.Tokens(TokensNew), ClaudeCodeProvider.Tokens(TokensWritten));

    /// <summary>For the «?»: what each number is and how much it re-read from cache.</summary>
    public string TokensTip => !HasTokens ? Loc.T("This AI doesn't report its tokens.")
        : Loc.T("Context: what the conversation takes up now.\n") +
          Loc.T("New: what it read for the first time in this turn (files, results…).\n") +
          Loc.T("Written: what the AI wrote (the most expensive).\n") +
          Loc.F("It also re-read {0} from its cache: at each step it reads the conversation again, ", ClaudeCodeProvider.Tokens(TokensCached)) +
          Loc.T("but that costs ~10% of a normal token.");

    public string SummaryText => Agents.Count switch
    {
        0 => "",
        1 => IsRunning ? Loc.T("1 agent working") : Loc.T("1 agent"),
        _ => IsRunning || WorkingCount > 0 ? Loc.F("{0} agents · {1} working", Agents.Count, WorkingCount) : Loc.F("{0} agents", Agents.Count),
    };

    /// <summary>Background subagents still working.</summary>
    public int BackgroundCount => Agents.Count(a => a.IsBackground && a.IsWorking);
    /// <summary>The strip under the chat: the turn is over but subagents are still working.</summary>
    public bool ShowBackgroundStrip => !IsRunning && BackgroundCount > 0;
    public string BackgroundText => BackgroundCount == 1
        ? Loc.T("1 subagent still running in the background")
        : Loc.F("{0} subagents still running in the background", BackgroundCount);

    /// <summary>Something new happened (for the tab's dot if it isn't being viewed).</summary>
    public event Action? Changed;

    /// <summary>The line under «thinking…»: tokens and agents («45.2k tokens read · 1.2k written · 3 agents»).</summary>
    public string LiveText
    {
        get
        {
            var parts = new List<string>();
            if (HasTokens) parts.Add(TokensText);
            if (Agents.Count > 1) parts.Add(SummaryText);
            return parts.Count == 0 ? Loc.T("See what it's doing") : string.Join("  ·  ", parts);
        }
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(TokensText));
        OnPropertyChanged(nameof(TokensTip));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(LiveText));
        OnPropertyChanged(nameof(BackgroundCount));
        OnPropertyChanged(nameof(ShowBackgroundStrip));
        OnPropertyChanged(nameof(BackgroundText));
    }

    partial void OnTokensNewChanged(long value) => Refresh();
    partial void OnTokensCachedChanged(long value) => Refresh();
    partial void OnContextSizeChanged(long value) => Refresh();
    partial void OnTokensWrittenChanged(long value) => Refresh();
    partial void OnHasTokensChanged(bool value) => Refresh();
    partial void OnWorkingCountChanged(int value) => Refresh();
    partial void OnIsRunningChanged(bool value) => Refresh();

    public AgentMonitor()
    {
        _timer.Tick += (_, _) => { foreach (var a in Agents.Where(a => a.IsWorking)) a.Tick(); };
    }

    private static string Now() => DateTime.Now.ToString("HH:mm:ss");

    private static string Short(string s, int max)
    {
        s = s.ReplaceLineEndings(" ").Trim();
        return s.Length > max ? s[..(max - 1)].TrimEnd() + Loc.T("…") : s;
    }

    /// <summary>A turn starts: the main agent receives your message.</summary>
    public void StartTurn(string provider, string userText)
    {
        // Subagents still in the background carry over to the new turn (their report hasn't arrived yet).
        var carry = Agents.Where(a => !a.IsMain && a.IsBackground && a.IsWorking).ToList();
        Agents.Clear();
        Feed.Clear();
        _byId.Clear();
        ProviderName = provider;
        TokensNew = TokensCached = TokensWritten = ContextSize = ContextWindow = 0;
        HasTokens = false;
        TurnLabel = Loc.F("Turn at {0:HH:mm} with {1}", DateTime.Now, provider);
        _main = new AgentRun { Id = "main", Name = provider, IsMain = true, Color = Palette[0], Prompt = userText, Kind = Loc.T("main") };
        Agents.Add(_main);
        foreach (var a in carry) { _byId[a.Id] = a; Agents.Add(a); }
        IsRunning = true;
        UpdateWorking();
        AddFeed(new AgentFeedItem(Now(), Loc.T("You"), YouColor, provider, _main.Color, Loc.T("“") + Short(userText, 220) + Loc.T("”"), "task"));
        _timer.Start();
        OnPropertyChanged(nameof(SummaryText));
    }

    /// <summary>You wrote to it while it worked (it's told right away, without waiting for it to finish).</summary>
    public void UserSaidLive(string text)
    {
        if (_main is null || !IsRunning) return;
        AddFeed(new AgentFeedItem(Now(), Loc.T("You"), YouColor, _main.Name, _main.Color, Loc.T("“") + Short(text, 220) + Loc.T("” (while it works)"), "task"));
    }

    public void EndTurn(bool cancelled = false)
    {
        if (!IsRunning) return;
        // Background ones keep going (unless you stopped it: that cuts everything).
        foreach (var a in Agents.Where(a => a.IsWorking && (cancelled || !a.IsBackground)).ToList())
        {
            a.CurrentAction = cancelled ? Loc.T("Stopped") : Loc.T("Finished");
            a.Finish(cancelled && !a.IsMain ? "failed" : "done");
        }
        if (_main is not null)
            AddFeed(new AgentFeedItem(Now(), _main.Name, _main.Color, null, null,
                cancelled ? Loc.T("Stopped.") : Loc.T("Finished the turn."), "end"));
        IsRunning = false;
        if (!Agents.Any(a => a.IsWorking)) _timer.Stop();
        UpdateWorking();
    }

    /// <summary>The background work was cut (another conversation, «Stop», the window closes).</summary>
    public void StopBackground()
    {
        foreach (var a in Agents.Where(a => a.IsBackground && a.IsWorking).ToList())
        {
            a.CurrentAction = Loc.T("Stopped");
            a.Finish("failed");
        }
        if (!IsRunning) _timer.Stop();
        UpdateWorking();
    }

    /// <summary>An AI event (on the UI thread).</summary>
    public void Handle(AgentEvent e)
    {
        if (_main is null) return;
        // With no turn open, only background subagents' output arrives.
        if (!IsRunning && e is not (SubagentActivityEvent or SubagentDoneEvent or SubagentBackgroundEvent or UsageEvent)) return;
        switch (e)
        {
            case TextEvent t:
                Step(_main, t.Text, isText: true);
                break;
            case ActivityEvent a:
                Step(_main, a.Text.Trim(), isText: false, isError: a.Text.TrimStart().StartsWith("↳", StringComparison.Ordinal));
                break;
            case ErrorEvent err:
                Step(_main, err.Text, isText: false, isError: true);
                break;
            case SubagentStartedEvent s:
            {
                var run = new AgentRun
                {
                    Id = s.Id, Name = s.Description, Kind = s.Kind, Prompt = s.Prompt,
                    Color = Palette[1 + (Agents.Count - 1) % (Palette.Length - 1)],
                };
                _byId[s.Id] = run;
                Agents.Add(run);
                AddFeed(new AgentFeedItem(Now(), _main.Name, _main.Color, run.Name, run.Color, Loc.T("Task: “") + Short(s.Prompt, 260) + Loc.T("”"), "task"));
                UpdateWorking();
                break;
            }
            case SubagentBackgroundEvent bg when _byId.TryGetValue(bg.Id, out var bgRun):
                bgRun.IsBackground = true;
                if (bgRun.ActionCount == 0) bgRun.CurrentAction = Loc.T("In the background: the main agent carries on");
                AddFeed(new AgentFeedItem(Now(), bgRun.Name, bgRun.Color, null, null,
                    Loc.T("Working in the background: its report will arrive when it finishes."), "text"));
                UpdateWorking();
                break;
            case SubagentActivityEvent sa when _byId.TryGetValue(sa.Id, out var sub):
                Step(sub, sa.Text, sa.IsText, isError: sa.Text.TrimStart().StartsWith("↳", StringComparison.Ordinal));
                break;
            case SubagentDoneEvent d when _byId.TryGetValue(d.Id, out var done):
            {
                done.Report = d.Report.Trim();
                done.CurrentAction = d.Failed ? Loc.T("Failed") : Loc.T("Finished");
                done.Finish(d.Failed ? "failed" : "done");
                int lines = done.Report.Split('\n').Length;
                AddFeed(new AgentFeedItem(Now(), done.Name, done.Color, _main.Name, _main.Color,
                    d.Failed ? Loc.T("Failed: ") + Short(d.Report, 200) : Loc.F("Report ({0} lines): “{1}”", lines, Short(d.Report, 200)), d.Failed ? "error" : "report"));
                if (!IsRunning && !Agents.Any(a => a.IsWorking)) _timer.Stop();
                UpdateWorking();
                break;
            }
            case CompactedEvent c:
                AddFeed(new AgentFeedItem(Now(), _main.Name, _main.Color, null, null,
                    Loc.T("Summarized the conversation to make room") + (c.Before > 0 ? $" ({ClaudeCodeProvider.Tokens(c.Before)} → {ClaudeCodeProvider.Tokens(c.After)})" : ""), "text"));
                break;
            case ContextWindowEvent cw:
                ContextWindow = cw.Tokens;
                break;
            case UsageEvent u:
            {
                var who = u.AgentId is { } id && _byId.TryGetValue(id, out var x) ? x : _main;
                if (!IsRunning && who.IsMain) break;
                long fresh = u.Input + u.CacheWrite;
                who.TokensNew += fresh;
                who.TokensCached += u.CacheRead;
                who.TokensWritten += u.Output;
                TokensNew += fresh;
                TokensCached += u.CacheRead;
                TokensWritten += u.Output;
                if (who.IsMain) ContextSize = u.Input + u.CacheRead + u.CacheWrite;
                HasTokens = true;
                break;
            }
        }
    }

    private void Step(AgentRun who, string text, bool isText, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        who.Steps.Add(new AgentStep(Now(), text.Trim(), isText, isError));
        if (who.Steps.Count > MaxSteps) who.Steps.RemoveAt(0);
        if (!isText) who.ActionCount++;
        who.CurrentAction = isText ? Loc.T("Writing: ") + Short(text, 120) : Short(text, 140);
        AddFeed(new AgentFeedItem(Now(), who.Name, who.Color, null, null,
            isText ? Short(text, 400) : text.Trim(), isError ? "error" : isText ? "text" : "action"));
    }

    private void AddFeed(AgentFeedItem item)
    {
        Feed.Add(item);
        if (Feed.Count > MaxFeed) Feed.RemoveAt(0);
        Changed?.Invoke();
    }

    private void UpdateWorking()
    {
        WorkingCount = Agents.Count(a => a.IsWorking);
        Refresh();
    }
}
