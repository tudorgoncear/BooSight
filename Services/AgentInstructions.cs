using Boo.Models;

namespace Boo.Services;

/// <summary>Texts handed to AIs: MCP server instructions, block for CLAUDE.md/AGENTS.md and connection snippets.</summary>
public static class AgentInstructions
{
    public const string ServerName = "boosight";

    /// <summary>The server's name when the app was called Boo: replaced with the new one in connected projects.</summary>
    public const string OldServerName = "boo";

    /// <summary>Block markers in CLAUDE.md, AGENTS.md and GEMINI.md (and the pre-rename ones).</summary>
    public const string BlockStart = "<!-- boosight:start -->", BlockEnd = "<!-- boosight:end -->";
    public const string OldBlockStart = "<!-- boo:start -->", OldBlockEnd = "<!-- boo:end -->";

    public static string McpUrl(int port) => $"http://localhost:{port}/mcp";
    public static string RestUrl(int port) => $"http://localhost:{port}/api/explanations";

    /// <summary>
    /// Instructions the MCP server announces on connection (AIs receive them automatically, once per session).
    /// It's the ONLY place where the full rules go: CLAUDE.md / AGENTS.md only state the project, so that
    /// the rules don't travel repeated in every message.
    /// </summary>
    public static string ServerInstructions(AppSettings s) =>
        $"""
        {Loc.AiLanguageNote}BooSight: the developer follows your work in this app and wants to understand WHY you make each decision.
        For `project` use the one BooSight's line in CLAUDE.md / AGENTS.md gives; if there's none, the root folder's name.
        Use explain_decision every time you make a relevant decision (architecture, dependencies, data, non-trivial code...).
        Always give the layer: frontend, backend, fullstack or infraestructura.
        In explain_decision also pass `lines` with where the code ended up («path:start-end»): the developer will see your why when hovering over those lines.
        If the user has their app open in BooSight's browser: browser_text to check that something appears or works (costs very little); browser_screenshot only to judge the design (an image costs hundreds of tokens). For responsive design, also look at it as ipad and iphone with browser_device.
        The developer's new questions arrive by themselves in the response of explain_decision (and answer_question): answer them with answer_question. Only if you finish a task without having called explain_decision, check get_pending_questions.
        Before deciding something that may clash with what's already decided, search with search_decisions (it only brings the relevant ones; don't list everything).
        Session handoff: when you finish a big part of the work or the context is very full, save the handoff with save_handoff (short: just enough to continue) and suggest the developer runs /clear (the new session receives it by itself). That way there's no need to compact.
        {Subagents(s)}
        The rules below are already the current ones: no need to request them with get_rules (only if the developer says they changed them).

        {FullRules(s)}
        """;

    /// <summary>What subagents do with BooSight (by default, nothing: the main agent explains for them).</summary>
    private static string Subagents(AppSettings s) => s.SubagentsExplain
        ? "Subagents also explain their decisions with explain_decision, with the same level of detail."
        : "If you're a subagent (another agent started you for part of the work), don't call explain_decision, get_pending_questions or save_handoff: " +
          "put the important decisions you made in your final report, one line each with its why. " +
          "If you're the main agent and you start subagents, explain with explain_decision the important decisions their reports bring.";

    /// <summary>
    /// The full rules: level of detail, what to explain, the developer's rules and, in learning mode, what they already
    /// know. They go in the server instructions and in get_rules (for AIs that don't read those instructions).
    /// </summary>
    public static string FullRules(AppSettings s)
    {
        var learning = Glossary.ForAi(s.LearningMode);
        var rules = $"""
            {Loc.AiLanguageNote}DETAIL LEVEL:
            {ExplanationDetail.For(s.Detail).Rules.Trim()}
            If any rule below contradicts the detail level, the detail level wins.

            WHAT TO EXPLAIN:
            {s.WhatToExplain.Trim()}

            RULES:
            {RulesInUiLanguage(s.Rules)}
            """;
        return learning.Length == 0 ? rules : rules + "\n\n" + learning;
    }

    /// <summary>
    /// The default rule says «Write in English»: with BooSight in Spanish, it clashes with the language note.
    /// It's swapped on the fly (also in already saved rules, which carry a copy of it). Rules saved by older
    /// versions say «Escribe en español» and get the opposite swap when the interface is in English.
    /// </summary>
    private static string RulesInUiLanguage(string rules) =>
        Loc.IsEnglish
            ? rules.Trim().Replace("Escribe en español", "Escribe en inglés", StringComparison.OrdinalIgnoreCase)
            : rules.Trim().Replace("Write in English", "Write in Spanish", StringComparison.OrdinalIgnoreCase);

    /// <summary>Current rules (get_rules and GET /api/rules).</summary>
    public static string RulesNow(AppSettings s) => FullRules(s);

    /// <summary>
    /// Block for CLAUDE.md / AGENTS.md / GEMINI.md: only which `project` to use and the fallback. The rules are NOT copied here:
    /// this file goes into the context of every message, and the rules already arrive once with the MCP server.
    /// </summary>
    /// <param name="readsServerInstructions">
    /// Claude Code receives the MCP server instructions; for the other AIs (AGENTS.md, GEMINI.md) a line is added
    /// so they ask for them with get_rules.
    /// </param>
    public static string ForProject(string? project, AppSettings s, bool readsServerInstructions = true)
    {
        var name = project is null ? "the name of the repository's root folder" : $"`{project}`";
        var rules = readsServerInstructions ? "" : "\nWhen starting a session, call `get_handoff` (what the previous session left) and read the rules with `get_rules`.";
        return $"""
            ## BooSight
            Use `project` = {name} in the `{ServerName}` tools.{rules}
            If you don't see those tools: tell the developer once (new session or `/mcp`) and meanwhile use the HTTP API (`GET http://localhost:{s.Port}/api/http`).
            """;
    }

    /// <summary>
    /// HTTP fallback. MCP tools are only loaded when the AI's session starts:
    /// if you ask it mid-session to read these instructions, it won't see them and has to use HTTP.
    /// </summary>
    public static string HttpFallback(int port) =>
        // One line: the details (paths, fields, curl) are only needed in that rare case and are requested from BooSight then.
        $"""
        ### If you don't see the {ServerName} tools
        They only load in a new session: tell the developer once (new session or `/mcp`). Meanwhile, don't skip the explanations: use BooSight's HTTP API, which does the same (how: `GET http://localhost:{port}/api/http`).
        """;

    /// <summary>How to use the HTTP API instead of the MCP tools (returned by GET /api/http).</summary>
    public static string HttpApiHelp(int port)
    {
        var b = $"http://localhost:{port}";
        return $$"""
            BooSight's HTTP API: the same as the MCP tools, for when you don't have them loaded.

            - POST {{b}}/api/explanations — records an explanation. JSON (the same as explain_decision):
              project, title, category ({{Categories.KeysForPrompt}}), layer ({{Layers.KeysForPrompt}}),
              context, decision, reasoning, alternatives, tradeoffs, files[], lines[] ("path:start-end"), codeSnippet, codeLanguage, agent.
              title and reasoning are required. The response carries pendingQuestions: the developer's new questions (empty if none).
            - GET  {{b}}/api/questions?project=NAME — pending questions (only if you finish without having recorded any explanation).
            - POST {{b}}/api/questions/ID/answer with {"answer": "..."} — answers a question.
            - GET  {{b}}/api/rules — current rules.
            - POST {{b}}/api/handoff with {"project", "state", "pending", "files": []} — handoff for the next session (before /clear).
            - GET  {{b}}/api/decisions/search?q=TEXT&project=NAME — searches what's already decided (only the relevant).
            - GET  {{b}}/api/decisions/ID — a whole decision.

            On Windows, write the JSON to a UTF-8 file and send it with
            curl -X POST URL -H "Content-Type: application/json" --data-binary @file.json
            (passing the JSON with -d on the command line may break accents).
            """;
    }

    public static string ClaudeCodeCommand(int port) =>
        $"claude mcp add --transport http --scope user {ServerName} {McpUrl(port)}";

    public static string CodexToml(int port) =>
        $"""
        # ~/.codex/config.toml
        [mcp_servers.{ServerName}]
        url = "{McpUrl(port)}"
        """;

    public static string CursorJson(int port) =>
        $$"""
        // .cursor/mcp.json  (Cursor)
        {
          "mcpServers": {
            "{{ServerName}}": { "url": "{{McpUrl(port)}}" }
          }
        }
        """;

    public static string McpJson(int port) =>
        $$"""
        {
          "mcpServers": {
            "{{ServerName}}": { "type": "http", "url": "{{McpUrl(port)}}" }
          }
        }
        """;

    public static string CursorOnlyJson(int port) =>
        $$"""
        {
          "mcpServers": {
            "{{ServerName}}": { "url": "{{McpUrl(port)}}" }
          }
        }
        """;

    public static string PowerShellExample(int port) =>
        $$"""
        $body = @{
          project      = "MyProject"
          title        = "Use IDbContextFactory instead of an injected DbContext"
          category     = "arquitectura"
          layer        = "backend"
          context      = "Blazor Server keeps the circuit alive for a long time"
          decision     = "Create one DbContext per operation with IDbContextFactory"
          reasoning    = "A DbContext isn't thread-safe and in a circuit it lives too long..."
          files        = @("Services/OrderService.cs")
          codeSnippet  = "await using var db = await _factory.CreateDbContextAsync();"
          codeLanguage = "csharp"
          agent        = "MyAgent"
        } | ConvertTo-Json

        Invoke-RestMethod -Method Post -Uri "{{RestUrl(port)}}" `
          -ContentType "application/json; charset=utf-8" `
          -Body ([Text.Encoding]::UTF8.GetBytes($body))
        """;

    /// <summary>Example of a good explain_decision call.</summary>
    public const string ExampleJson =
        """
        {
          "project": "OnlineShop",
          "title": "Use IDbContextFactory instead of injecting the DbContext",
          "category": "arquitectura",
          "layer": "backend",
          "context": "OrderService is used from Blazor Server components. Each user's circuit lives while they keep the tab open.",
          "decision": "OrderService receives IDbContextFactory<AppDbContext> and creates a short-lived DbContext for each operation.",
          "reasoning": "A DbContext injected as scoped would live as long as the circuit: hours. It would pile up entities in the change tracker and, if two UI events arrive at once, it would throw 'A second operation was started on this context'. With the factory each operation has its own context, short-lived and with no shared state.",
          "alternatives": "Transient DbContext: avoids sharing, but each component that injects it holds it for its whole life. OwningComponentBase: works, but forces inheriting from a base class in every component.",
          "tradeoffs": "You have to remember 'await using' in every method. Returned entities are detached: to update them you have to attach them or read them again.",
          "files": ["Services/OrderService.cs", "Program.cs"],
          "codeLanguage": "csharp",
          "codeSnippet": "public async Task<Order?> GetAsync(int id)\n{\n    await using var db = await _factory.CreateDbContextAsync();\n    return await db.Orders.AsNoTracking()\n        .Include(o => o.Lines)\n        .FirstOrDefaultAsync(o => o.Id == id);\n}",
          "agent": "Claude Code"
        }
        """;

    /// <summary>Full guide in plain text (goes at the start of the file for the AI).</summary>
    public static string PlainGuide(AppSettings s)
    {
        static string OneLine(string json) => System.Text.RegularExpressions.Regex.Replace(json, @"\s+", "");
        var mcpJson = OneLine(McpJson(s.Port));
        var cursorJson = OneLine(CursorOnlyJson(s.Port));
        var url = McpUrl(s.Port);

        return $"""
            INSTRUCTIONS FOR THE AI — CONNECTING TO BOOSIGHT

            The developer wants you to explain the WHY of every decision you make in this project.
            They read it in the BooSight desktop app, which exposes a local MCP server.

            MCP server: {url}   (name: {ServerName}, transport: streamable HTTP)

            STEP 1. Check that the app is open: GET http://localhost:{s.Port}/ must answer "BooSight funcionando".
                    If it doesn't answer, ask the developer to open BooSight and wait.

            STEP 2. Register the MCP server according to your tool (if you can't, show the developer the command):
              - Claude Code: {ClaudeCodeCommand(s.Port)}
                             or, for this project only, in .mcp.json: {mcpJson}
              - Codex CLI:   in ~/.codex/config.toml → [mcp_servers.{ServerName}] url = "{url}"
              - Cursor:      in .cursor/mcp.json → {cursorJson}
              MCP tools only appear in a new session. If you're mid-session and don't see explain_decision,
              DON'T wait: use the HTTP API now (GET http://localhost:{s.Port}/api/http explains how)
              and tell the developer to open a new session or run /mcp to load the tools.

            STEP 3. Save the rules in the project: add the block below (with its markers) at the end of CLAUDE.md
                    (Claude Code) or AGENTS.md (Codex, Cursor and others) at the repository root. If a block already exists
                    between the same markers, replace it. Use the root folder's name as project.

            STEP 4. Call get_rules and tell the developer in one sentence that you're connected. The questions they ask you
                    arrive in the response of each explain_decision (pendingQuestions in the HTTP API).

            ===== BLOCK FOR CLAUDE.md / AGENTS.md =====
            {ProjectBlock(s)}
            ===== END OF BLOCK =====
            """;
    }

    /// <summary>Block with markers, same as the one "Connect project" writes.</summary>
    public static string ProjectBlock(AppSettings s) =>
        $"{BlockStart}\n{ForProject(null, s, readsServerInstructions: false).Trim()}\n{BlockEnd}";

    public static string CurlExample(int port) =>
        $$"""
        curl -X POST {{RestUrl(port)}} -H "Content-Type: application/json" -d '{
          "project": "MyProject",
          "title": "Use IDbContextFactory instead of an injected DbContext",
          "category": "arquitectura",
          "layer": "backend",
          "context": "Blazor Server keeps the circuit alive for a long time",
          "decision": "Create one DbContext per operation with IDbContextFactory",
          "reasoning": "A DbContext isn't thread-safe and lives too long in a circuit...",
          "files": ["Services/OrderService.cs"],
          "codeSnippet": "await using var db = await _factory.CreateDbContextAsync();",
          "codeLanguage": "csharp",
          "agent": "MyAgent"
        }'
        """;
}
