namespace Boo.Services;

/// <summary>A field of a level's sample explanation (what the developer would see in BooSight).</summary>
public sealed record ExampleField(string Label, string Text, bool IsCode = false);

/// <summary>
/// Explanation detail level: how much the AI explains and, therefore, how many tokens it spends.
/// What costs most is what the AI WRITES (each explanation); the instructions are cached and cost little.
/// </summary>
public sealed record DetailLevel(
    string Key,
    string Name,
    string Tagline,
    bool Recommended,
    IReadOnlyList<string> Explains,
    IReadOnlyList<string> Skips,
    int MinPerTask,
    int MaxPerTask,
    IReadOnlyList<ExampleField> Example,
    string Rules)
{
    /// <summary>Tokens the AI would write for the sample explanation (text ÷ 3.5 + ~40 for the call format).</summary>
    public int TokensPerExplanation => (int)Math.Round(((ExplanationDetail.ExampleTitle.Length + Example.Sum(f => f.Text.Length)) / 3.5 + 40) / 10) * 10;
}

public static class ExplanationDetail
{
    public const string Default = "normal";

    /// <summary>What a typical task with code changes writes, without explanations (for comparison).</summary>
    public const int TypicalTaskTokens = 4000;

    private static string Title => Loc.T("Use IDbContextFactory instead of injecting the DbContext");

    public static readonly IReadOnlyList<DetailLevel> Levels =
    [
        new("breve", Loc.T("Brief"), Loc.T("Only the big decisions, in two sentences."), false,
            Explains:
            [
                Loc.T("Architecture: layers, patterns and how the pieces talk to each other"),
                Loc.T("New libraries or dependencies"),
                Loc.T("Database changes"),
                Loc.T("Security: authentication, permissions, secrets"),
            ],
            Skips:
            [
                Loc.T("Non-trivial code, refactors, performance and configuration"),
                Loc.T("Context, alternatives and pros and cons"),
                Loc.T("Code snippets"),
            ],
            MinPerTask: 0, MaxPerTask: 2,
            Example:
            [
                new(Loc.T("Decision"), Loc.T("OrderService creates a short-lived DbContext in each operation.")),
                new(Loc.T("Why"), Loc.T("In Blazor Server the circuit lives for hours: an injected DbContext would pile up entities and fail if two operations arrive at once.")),
                new(Loc.T("Files"), "Services/OrderService.cs"),
            ],
            Rules:
            """
            Detail level: BRIEF. The developer wants to spend few tokens.
            - Explain ONLY big decisions: architecture, new libraries or dependencies, database changes and security. Nothing else, even if it appears in the list below.
            - Fill in only title, category, layer, decision (1 sentence), reasoning (2-3 sentences) and files.
            - Don't send context, alternatives, tradeoffs or codeSnippet.
            - If a task has no big decision, don't call explain_decision.
            """),

        new("normal", Loc.T("Normal"), Loc.T("The decisions that matter, with their why and without repeating the code."), true,
            Explains:
            [
                Loc.T("Everything in Brief"),
                Loc.T("Non-trivial code: async, errors, cache, transactions"),
                Loc.T("Refactors and changes of approach"),
                Loc.T("Performance, if there was a decision"),
            ],
            Skips:
            [
                Loc.T("Small changes and routine configuration"),
                Loc.T("Pros and cons, unless there's a real cost or risk"),
                Loc.T("Code snippets, unless the code is the decision (max. 15 lines)"),
            ],
            MinPerTask: 1, MaxPerTask: 3,
            Example:
            [
                new(Loc.T("Context"), Loc.T("OrderService is used from Blazor Server components, whose circuit lives while the tab is open.")),
                new(Loc.T("Decision"), Loc.T("OrderService receives IDbContextFactory<AppDbContext> and creates a short-lived DbContext in each operation.")),
                new(Loc.T("Why"), Loc.T("A DbContext injected as scoped would live as long as the circuit: hours. It would pile up entities in the change tracker and, if two events arrived at once, throw “A second operation was started on this context”. With the factory each operation has its own context, short-lived and with no shared state.")),
                new(Loc.T("Alternatives"), Loc.T("Transient DbContext: ruled out because each component would hold on to it for its whole life.")),
                new(Loc.T("Files"), "Services/OrderService.cs, Program.cs"),
            ],
            Rules:
            """
            Detail level: NORMAL.
            - Explain the relevant decisions from the list below. Don't explain small changes, routine configuration or obvious code.
            - reasoning in 3-5 sentences; context and alternatives in 1-2 sentences each, only if they add something.
            - tradeoffs only if there's a real cost or risk.
            - codeSnippet only if the code IS the decision (an algorithm, a query, a pattern), 15 lines max: the developer already sees the changes in the diff.
            - Group into a single explanation small changes that answer the same decision.
            """),

        new("completo", Loc.T("Full"), Loc.T("Everything, in depth and with the code: for learning."), false,
            Explains:
            [
                Loc.T("Everything in Normal"),
                Loc.T("Configuration and infrastructure"),
                Loc.T("What each pattern or concept it uses is and why it fits"),
            ],
            Skips:
            [
                Loc.T("Only trivial things: renames, typos, formatting"),
            ],
            MinPerTask: 3, MaxPerTask: 5,
            Example:
            [
                new(Loc.T("Context"), Loc.T("OrderService is used from Blazor Server components. Each user's circuit lives while they have the tab open.")),
                new(Loc.T("Decision"), Loc.T("OrderService receives IDbContextFactory<AppDbContext> and creates a short-lived DbContext in each operation.")),
                new(Loc.T("Why"), Loc.T("A DbContext injected as scoped would live as long as the circuit: hours. It would pile up entities in the change tracker and, if two UI events arrived at once, throw “A second operation was started on this context”. With the factory each operation has its own context, short-lived and with no shared state.")),
                new(Loc.T("Alternatives"), Loc.T("Transient DbContext: avoids sharing, but every component that injects it holds on to it for its whole life. OwningComponentBase: works, but forces every component to inherit from a base class.")),
                new(Loc.T("Pros and cons"), Loc.T("You have to remember “await using” in every method. The returned entities are detached: to update them you have to attach them or read them again.")),
                new(Loc.T("Files"), "Services/OrderService.cs, Program.cs"),
                new(Loc.T("Code"), "public async Task<Order?> GetAsync(int id)\n{\n    await using var db = await _factory.CreateDbContextAsync();\n    return await db.Orders.AsNoTracking()\n        .Include(o => o.Lines)\n        .FirstOrDefaultAsync(o => o.Id == id);\n}", IsCode: true),
            ],
            Rules:
            """
            Detail level: FULL. The developer wants to learn in depth.
            - Explain everything in the list below.
            - Fill in every field: context, decision, reasoning, alternatives, tradeoffs, files and a codeSnippet with the key code (~40 lines max).
            - If you use a pattern or concept, explain what it is and why it fits here.
            """),
    ];

    public static string ExampleTitle => Title;

    public static DetailLevel For(string? key) =>
        Levels.FirstOrDefault(l => l.Key == key) ?? Levels.First(l => l.Key == Default);
}
