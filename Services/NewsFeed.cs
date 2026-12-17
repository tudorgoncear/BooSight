using System.Reflection;

namespace Boo.Services;

/// <summary>A BooSight version: number, date, what it's about and what it brings. IsNew = you hadn't seen it yet.</summary>
public sealed record ReleaseNote(string Version, string Date, string Title, IReadOnlyList<string> Points, bool IsNew = false);

/// <summary>
/// Release notes on the home screen: BooSight's version history, newest first.
/// Versions after the last one you saw are marked as new until you see them.
/// </summary>
public static class NewsFeed
{
    /// <summary>This BooSight's version (the .csproj one), without the build part: «1.0.0».</summary>
    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version is { } v
        ? new Version(v.Major, v.Minor, Math.Max(0, v.Build))
        : new Version(0, 1, 0);

    /// <summary>The stage BooSight is in, shown next to the version everywhere («Early Preview · v0.1.0»).</summary>
    public const string Stage = "Early Preview";

    public static string Label => $"{Stage} · v{Current}";

    /// <summary>Version history, newest first. When releasing a version: add it at the top and bump &lt;Version&gt;.</summary>
    public static readonly IReadOnlyList<ReleaseNote> Releases =
    [
        new("0.1.0", Loc.T("Dec 17, 2026"), Loc.T("Early Preview: the first public version"),
        [
            Loc.T("Your AI explains every decision while it works: what it decided, why, and what it ruled out. Connect Claude Code, Codex, Cursor or any MCP-compatible agent."),
            Loc.T("Accept or undo each change the AI makes, with its diff, and find any decision again later in its history."),
            Loc.T("A full editor: file tree, tabs, up to four editors side by side, terminal, git, a built-in browser, and run and debug your projects."),
            Loc.T("Chat with Claude Code, Codex, Ollama or any OpenAI-compatible API, with or without a project open."),
            Loc.T("It's an early preview: things will change and some will break. Tell us with “Problem or idea”, top right."),
        ]),
    ];

    /// <summary>The versions, with «New» on those after <paramref name="lastSeen"/>.</summary>
    public static IReadOnlyList<ReleaseNote> WithNew(string? lastSeen)
    {
        // Nothing seen yet (first time with release notes): the current version is the new one.
        var seen = Version.TryParse(lastSeen, out var v) ? v : null;
        return Releases.Select(r => r with
        {
            IsNew = seen is null ? Version.Parse(r.Version) == Current : Version.Parse(r.Version) > seen,
        }).ToList();
    }
}
