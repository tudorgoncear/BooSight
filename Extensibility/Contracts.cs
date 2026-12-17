using System.Windows;

namespace Boo.Extensibility;

/// <summary>
/// A BooSight extension: a .dll in the «extensions» folder next to BooSight.exe with a public class implementing
/// this (and a parameterless constructor). BooSight starts it when opening, after the main window.
/// </summary>
public interface IBooExtension
{
    /// <summary>Stable identifier, e.g. «boosight.pro».</summary>
    string Id { get; }

    /// <summary>Name the user sees.</summary>
    string Name { get; }

    /// <summary>The contract version it was compiled against (<see cref="Contract.Version"/>). If it doesn't match, it isn't loaded.</summary>
    int ContractVersion { get; }

    /// <summary>Starts (on the UI thread). Anything slow goes to a Task: BooSight doesn't wait.</summary>
    void Start(IBooHost host);

    /// <summary>When BooSight closes.</summary>
    void Stop() { }
}

public static class Contract
{
    /// <summary>Bump it when removing or changing something in this contract (adding doesn't change it).</summary>
    public const int Version = 2;
}

/// <summary>What BooSight offers an extension.</summary>
public interface IBooHost
{
    /// <summary>BooSight version («1.5.6»).</summary>
    string Version { get; }

    /// <summary>BooSight's data folder (%LocalAppData%\BooSight). An extension keeps its data in its own subfolder.</summary>
    string DataDirectory { get; }

    /// <summary>«es» or «en».</summary>
    string Language { get; }

    /// <summary>
    /// What has been done today, numbers only: distinct projects opened, times saved and times the AI
    /// worked. For the usage count («opened it» versus «uses it to code»). No names or paths.
    /// </summary>
    UsageTodayInfo TodayUsage => new(0, 0, 0);

    /// <summary>The account and what its plan includes (signed out and free if no extension has set one).</summary>
    IAccount Account { get; }

    /// <summary>
    /// The extension that handles accounts registers here. From then on BooSight shows «Sign in» / «Your account»
    /// and unlocks commands according to <see cref="IAccount.Has"/>. Without any, accounts aren't mentioned.
    /// </summary>
    void SetAccount(IAccount account);

    /// <summary>
    /// Whether the user agreed to send this to BooSight's server: «usage» (the daily count) or «crashes» (crash
    /// reports). Ask before every send: the answer can change at any time in Settings, and until the user answers it's no.
    /// </summary>
    bool MaySend(string what) => false;

    /// <summary>The AI used last time («Claude Code», «Ollama · qwen3:4b»…), or null.</summary>
    string? FavoriteProvider { get; }

    /// <summary>Encrypts a secret (a token) with the Windows user, to store it. Null if there's nothing.</summary>
    string? Protect(string? plain);

    /// <summary>The reverse of <see cref="Protect"/>. Null if it can't (another user, broken data).</summary>
    string? Unprotect(string? cipher);

    /// <summary>Adds an action to the command palette (Ctrl+K) on Home and in each project.</summary>
    void AddCommand(BooCommand command);

    /// <summary>The saved explanations (of one project, or all).</summary>
    IReadOnlyList<ExplanationInfo> Explanations(string? project = null);

    /// <summary>A new explanation arrives from an AI (on the UI thread).</summary>
    event Action<ExplanationInfo>? ExplanationAdded;

    /// <summary>A short notice in BooSight's notice bar.</summary>
    void Notify(string message);

    /// <summary>To BooSight's log (boosight.log).</summary>
    void Log(string message);

    /// <summary>A failure to the log, with what was being done.</summary>
    void Error(string doing, Exception ex);

    /// <summary>
    /// Crash reports saved and not yet sent (closes due to a failure, unexpected errors, abrupt closes).
    /// Already free of personal data: paths reduced to the file name, no Windows user and no emails.
    /// </summary>
    IReadOnlyList<CrashReportInfo> PendingCrashReports() => [];

    /// <summary>That report has been sent: BooSight deletes it.</summary>
    void CrashReportSent(string id) { }

    /// <summary>Permanent rejection. The host keeps the copy for local diagnosis.</summary>
    void CrashReportRejected(string id, int status) { }

    /// <summary>There's a new report (may arrive from any thread).</summary>
    event Action? CrashReported { add { } remove { } }

    /// <summary>
    /// The extension that can send the user's problems and ideas («Send a problem or an idea») registers here.
    /// The function returns null if it arrived, or the problem in one sentence for the user.
    /// </summary>
    void SetFeedbackSender(Func<FeedbackInfo, Task<string?>> send) { }
}

/// <summary>A problem or idea written by the user. Kind: «problema» or «idea». Technical: versions and log (no personal data), or null.</summary>
public sealed record UsageTodayInfo(int Projects, int Saves, int Ai);

public sealed record FeedbackInfo(string Kind, string Title, string Text, string? Email, string? Technical);

/// <summary>A pending crash report: its identifier and the JSON exactly as saved.</summary>
public sealed record CrashReportInfo(string Id, string Json);

/// <summary>
/// An action in the palette. <paramref name="Feature"/>: the plan feature it needs (<see cref="Features"/>); if the account doesn't
/// have it, choosing it makes BooSight show the plans instead of running it. <paramref name="Run"/> receives the window it was requested from.
/// </summary>
public sealed record BooCommand(string Id, string Title, string? Feature, Action<Window?> Run, string Keywords = "");

/// <summary>An explanation, read-only.</summary>
public sealed record ExplanationInfo(
    string Id, string Project, string Title, string Category, string Layer,
    string? Decision, string Reasoning, IReadOnlyList<string> Files, string? Agent, DateTime CreatedAt);

/// <summary>The plans. Free is all of the open source code.</summary>
public enum Plan { Free, Pro, Team, Enterprise }

/// <summary>The paid features, by name. The account's licence says which ones it has.</summary>
public static class Features
{
    public const string CloudSync = "sincronizacion";      // cloud copy of explanations and conversations
    public const string TeamDecisions = "decisiones-equipo"; // decisions shared with the team
    public const string Sso = "sso";                       // company sign-in (Google, Microsoft, SAML/OIDC)
    public const string Audit = "auditoria";               // exportable activity log
    public const string Branding = "marca";                // the company's brand in BooSight
}

/// <summary>
/// The account, as BooSight sees it. Set by an extension (<see cref="IBooHost.SetAccount"/>), which is the one that knows
/// which server it talks to and how it checks the plan: BooSight only shows this and calls these methods.
/// </summary>
public interface IAccount
{
    bool SignedIn { get; }
    string? Email { get; }
    Plan Plan { get; }

    /// <summary>How long the plan stays valid without internet (null if unknown).</summary>
    DateTime? ValidUntil { get; }

    /// <summary>Does the plan (checked and not expired) include this feature?</summary>
    bool Has(string feature);

    /// <summary>
    /// Signs in (usually by opening a page in the browser). <paramref name="showCode"/> receives the code that
    /// has to match on the page, if any. Returns null if it went well, or the problem in one sentence for the user.
    /// </summary>
    Task<string?> SignInAsync(Action<string> showCode, CancellationToken ct);

    void SignOut();

    /// <summary>Opens the plans page.</summary>
    void OpenPlans();

    /// <summary>The session or plan changed (may arrive from another thread).</summary>
    event Action? Changed;
}
