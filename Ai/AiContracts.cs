namespace Boo.Ai;

/// <summary>What the AI may do in the project during a turn.</summary>
public enum PermissionMode
{
    /// <summary>Reads and edits files without asking. Doesn't run commands.</summary>
    Edit,
    /// <summary>Only reads and suggests: touches nothing.</summary>
    ReadOnly,
    /// <summary>Edits and runs commands without asking (agents only).</summary>
    Full,
}

/// <summary>One turn: the message, the permission mode and the attached images (local paths; there may be none).</summary>
/// <param name="Model">Chosen model («opus», «sonnet»…) or null for the AI's default.</param>
/// <param name="Effort">Chosen effort («low», «medium», «high», «xhigh», «max») or null for automatic.</param>
public sealed record TurnRequest(string WorkingDirectory, string ProjectName, string Prompt, PermissionMode Mode,
    IReadOnlyList<string>? Images = null, string? Model = null, string? Effort = null, IReadOnlyList<string>? ExtraDirs = null)
{
    public IReadOnlyList<string> ImageList => Images ?? [];
    /// <summary>Other folders that are part of the project (e.g. one of its microservices): the AI may read and edit them.</summary>
    public IReadOnlyList<string> ExtraDirList => ExtraDirs ?? [];
}

/// <summary>What happens during a turn, in the order it happens.</summary>
public abstract record AgentEvent;
public sealed record TextEvent(string Text) : AgentEvent;
public sealed record ActivityEvent(string Text) : AgentEvent;
public sealed record ErrorEvent(string Text) : AgentEvent;
public sealed record DoneEvent(string? Summary) : AgentEvent;

/// <summary>The AI runs a command (Bash/PowerShell): for the read-only terminal tab where you watch them flow.</summary>
public sealed record CommandStartedEvent(string Id, string Command, string? Description, bool Background) : AgentEvent;

/// <summary>What a command returned (or what it kept writing, if a background process was being watched).</summary>
public sealed record CommandOutputEvent(string Id, string Output, bool IsError) : AgentEvent;

// ── Agents and tokens (the «Agents» tab in the terminal panel and the «thinking…» strip) ──

/// <summary>
/// What one model call cost. AgentId = the subagent that made it (null = the main agent).
/// Input = what it newly read; cache = what it re-read (much cheaper); output = what it wrote.
/// </summary>
public sealed record UsageEvent(string? AgentId, long Input, long Output, long CacheRead, long CacheWrite) : AgentEvent;

/// <summary>The main agent started a subagent: the task it gave it (and its type, if stated).</summary>
public sealed record SubagentStartedEvent(string Id, string Description, string Prompt, string? Kind) : AgentEvent;

/// <summary>What a subagent is doing: an action («Read X») or what it is saying (IsText).</summary>
public sealed record SubagentActivityEvent(string Id, string Text, bool IsText) : AgentEvent;

/// <summary>
/// The AI summarised the conversation to make room (Claude Code: «compact»). Auto = because it was filling up (otherwise you asked
/// with /compact). Tokens before and after (0 if not stated).
/// </summary>
public sealed record CompactedEvent(bool Auto, long Before, long After) : AgentEvent;

/// <summary>How much fits in the model's memory (its context window: 200k, 1M…), if the AI says.</summary>
public sealed record ContextWindowEvent(long Tokens) : AgentEvent;

/// <summary>The AI has read a message you sent while it was working (it takes it into account from now on).</summary>
public sealed record LiveMessageReadEvent(string Text) : AgentEvent;

/// <summary>
/// The subagent was started in the background: the main agent carries on and the report arrives later (even
/// after the turn has ended). Until then it is still «working».
/// </summary>
public sealed record SubagentBackgroundEvent(string Id) : AgentEvent;

/// <summary>The subagent finished and returned its report to the main agent (or failed).</summary>
public sealed record SubagentDoneEvent(string Id, string Report, bool Failed) : AgentEvent;

/// <summary>
/// An AI you can talk to from BooSight.
/// Agents (Claude Code, Codex) edit the code themselves through their CLI;
/// API models use BooSight's file tools.
/// </summary>
public interface IAiProvider
{
    string Name { get; }

    /// <summary>Runs one conversation turn. Throws OperationCanceledException if cancelled.</summary>
    Task RunTurnAsync(TurnRequest request, IProgress<AgentEvent> events, CancellationToken ct);

    /// <summary>Starts a new conversation (forgets the history).</summary>
    void ResetConversation();

    /// <summary>What is needed to continue the conversation after closing BooSight (session id, history…). Null if none.</summary>
    string? SaveState();

    /// <summary>Restores a conversation saved with <see cref="SaveState"/>.</summary>
    void LoadState(string? state);

    /// <summary>Can it be sent messages while it works (and take them into account in that same work)?</summary>
    bool SupportsLiveMessages => false;

    /// <summary>Sends it a message while it works. False if that is no longer possible (it finished or doesn't support it): then it is queued.</summary>
    bool SendLive(string text) => false;

    /// <summary>It stops being used (another conversation, another AI, the window closes): nothing of its own may be left running.</summary>
    void Close() { }
}

/// <summary>An option in the AI picker. Creates the provider when chosen.</summary>
public sealed record ProviderOption(string Name, string Kind, string Description, Func<IAiProvider> Create)
{
    public string? ModelKey { get; init; }
    public IReadOnlyList<string> Models { get; init; } = [];
    public bool AllowCustomModel { get; init; }
    public string? DefaultModel { get; init; }
    public Func<string, Task<string[]>>? DiscoverModels { get; init; }
    public override string ToString() => Name;
}
