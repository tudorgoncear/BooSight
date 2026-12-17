using System.ComponentModel;
using System.Text;
using Boo.Models;
using Boo.Services;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace Boo.Server;

/// <summary>MCP tools AIs use to explain their decisions.</summary>
[McpServerToolType]
public sealed class ExplanationTools(ExplanationStore store, SettingsStore settings, IHttpContextAccessor http)
{
    [McpServerTool(Name = "explain_decision")]
    [Description("Records and shows the developer a decision you just made (architecture, dependency, data model, non-trivial code...). " +
                 "Explain above all the WHY, right after writing the code and with the detail the rules' level asks for " +
                 "(group into one the changes that answer the same decision).")]
    public async Task<string> ExplainDecision(
        [Description("Project name (the one given in CLAUDE.md/AGENTS.md or, if none, the repository's root folder).")] string project,
        [Description("Short title of the decision, e.g. 'Use IDbContextFactory instead of an injected DbContext'.")] string title,
        [Description("Category: " + Categories.KeysForPrompt)] string category,
        [Description("What you decided or did, in 1-3 sentences.")] string decision,
        [Description("WHY: the reasoning behind the decision. It's the most important part; be concrete.")] string reasoning,
        // Optional in the schema so as not to break clients that cached the tool's previous version,
        // but the description always asks for it and the response reminds the AI if it's missing.
        [Description("ALWAYS: the layer it affects. frontend (UI, components, pages, styles, client state) | backend (API, services, business logic, data access) | fullstack (both) | infraestructura (DB, deployment, CI, configuration).")] string? layer = null,
        [Description("What problem or situation there was before deciding.")] string? context = null,
        [Description("Alternatives you considered and why you ruled them out.")] string? alternatives = null,
        [Description("Consequences, costs or risks of this decision (trade-offs).")] string? tradeoffs = null,
        [Description("Paths of the files created or modified.")] string[]? files = null,
        [Description("Key code snippet, only if the detail level asks for it (never whole files).")] string? codeSnippet = null,
        [Description("Snippet language: csharp, sql, xaml, ts, json...")] string? codeLanguage = null,
        [Description("Your agent/model name, e.g. 'Claude Code (Opus)', 'Codex'.")] string? agent = null,
        [Description("Where this decision's code ended up in the files, as «path:start-end» (e.g. 'Services/OrderService.cs:40-58'). BooSight marks those lines in the editor and, on hover, shows this why.")] string[]? lines = null,
        [Description("Technical concepts this decision uses, each as «Name: one-sentence definition» (e.g. 'Repository: a class that hides how data is stored'). With learning mode on, required for those the developer doesn't know yet.")] string[]? concepts = null)
    {
        var input = new ExplanationInput(project, title, category, context, decision, reasoning,
                                         alternatives, tradeoffs, files, codeSnippet, codeLanguage, agent, layer, lines, concepts);
        var e = Explanation.Create(input, UserAgent());
        await store.AddAsync(e);

        var reply = new StringBuilder($"Explanation recorded (id {e.Id}).");
        if (e.Layer == "sin-indicar")
            reply.Append(" The layer is missing: in the next calls set layer = frontend, backend, fullstack or infraestructura.");

        // New questions go right here: no extra calls to get_pending_questions. If there are none, nothing.
        reply.Append(QuestionsText(await store.TakeNewQuestionsAsync(e.Project)));
        return reply.ToString();
    }

    /// <summary>The questions, ready to answer with answer_question. Empty if there are none.</summary>
    internal static string QuestionsText(IReadOnlyList<PendingQuestion> questions)
    {
        if (questions.Count == 0) return "";
        var sb = new StringBuilder($"\n\nThe developer has asked you ({questions.Count}). Answer with answer_question:\n");
        foreach (var q in questions)
            sb.AppendLine($"\n- questionId: {q.QuestionId}\n  About: \"{q.ExplanationTitle}\" ({q.Project})\n  Question: {q.Question}");
        return sb.ToString();
    }

    [McpServerTool(Name = "save_handoff")]
    [Description("Saves this session's handoff for the next one: call it before a /clear (or when the context is very full). " +
                 "The new session receives it by itself when it starts, and the developer can review it in BooSight. Write for someone who hasn't seen this conversation, " +
                 "but short: state and pending together, about 1,500 characters at most (whatever isn't needed to continue, out).")]
    public string SaveHandoff(
        [Description("Project name (the same as in explain_decision).")] string project,
        [Description("State: what's done, how the code ended up, decisions made and what you need to know to continue (paths, commands, pitfalls).")] string state,
        [Description("Pending: what's left, in order, starting with the next thing to do.")] string pending,
        [Description("Key files to continue.")] string[]? files = null,
        [Description("Your agent/model name.")] string? agent = null)
    {
        if (string.IsNullOrWhiteSpace(state) && string.IsNullOrWhiteSpace(pending))
            return "The handoff is empty: write at least the state or what's pending.";
        if (string.IsNullOrWhiteSpace(project)) return "project is missing: the handoff belongs to a project.";
        Handoffs.Add(project, state, pending, files, agent ?? UserAgent());
        int length = (state?.Length ?? 0) + (pending?.Length ?? 0);
        if (length > 2000)
            return $"Handoff saved, but it's long ({length} characters) and the new session loads it whole. " +
                   "Call save_handoff again with a summary of about 1,500 characters (it replaces this one) and then tell the developer they can run /clear.";
        return "Handoff saved. Tell the developer they can run /clear now: with Claude Code the new session receives it by itself; " +
               "with other AIs, the new session requests it with get_handoff.";
    }

    [McpServerTool(Name = "get_handoff")]
    [Description("The handoff the previous session of this project left (save_handoff). Claude Code receives it by itself after /clear; " +
                 "other AIs, call it when starting a session. It's delivered once.")]
    public string GetHandoff([Description("Project name.")] string project)
    {
        var text = string.IsNullOrWhiteSpace(project) ? "" : Handoffs.TakeForNewSession(project);
        return text.Length > 0 ? text : "There's no pending handoff for this project.";
    }

    [McpServerTool(Name = "get_pending_questions")]
    [Description("Returns the questions the developer has asked you from BooSight about your explanations. New ones already arrive by themselves in the response of explain_decision and answer_question: call it only if you finish a task without having called either.")]
    public async Task<string> GetPendingQuestions(
        [Description("Project name. Empty = all projects.")] string? project = null)
    {
        var questions = await store.TakePendingQuestionsAsync(project);
        if (questions.Count == 0) return "No pending questions.";

        var sb = new StringBuilder($"There are {questions.Count} question(s). Answer them with answer_question:\n");
        foreach (var q in questions)
            sb.AppendLine($"\n- questionId: {q.QuestionId}\n  About: \"{q.ExplanationTitle}\" ({q.Project})\n  Question: {q.Question}");
        return sb.ToString();
    }

    [McpServerTool(Name = "answer_question")]
    [Description("Answers a developer's question (those arriving in the response of explain_decision or get_pending_questions). Explain clearly, with examples if they help.")]
    public async Task<string> AnswerQuestion(
        [Description("The question's questionId.")] string questionId,
        [Description("Tu respuesta.")] string answer)
    {
        var id = questionId.Trim();
        var project = await store.ProjectOfQuestionAsync(id);
        if (!await store.AnswerAsync(id, answer)) return $"There's no question with id '{questionId}'.";
        // If it asked something else meanwhile (in that project), it goes here too.
        return "Answer sent to the developer." + (project is null ? "" : QuestionsText(await store.TakeNewQuestionsAsync(project)));
    }

    [McpServerTool(Name = "get_rules")]
    [Description("Returns BooSight's rules: what you have to explain and how. If you already have them in the server instructions, it isn't needed (only if the developer says they changed them).")]
    public string GetRules() => AgentInstructions.RulesNow(settings.Current);

    [McpServerTool(Name = "search_decisions", ReadOnly = true)]
    [Description("Searches the already explained decisions for those related to something (e.g. 'jwt authentication', 'product pagination', " +
                 "'CatalogService'). Returns only date, title, id and a summary of the most relevant: use it before deciding something that may " +
                 "clash with what's already decided, instead of listing everything. To see a whole one, get_decision.")]
    public async Task<string> SearchDecisions(
        [Description("What you're looking for: words, a concept, a class or a file. Accents and case don't matter.")] string query,
        [Description("Project name. Empty = all.")] string? project = null,
        [Description("Maximum results (8 by default).")] int limit = 8)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Write what you're looking for in query.";
        var hits = await store.SearchAsync(project, query, Math.Clamp(limit, 1, 30));
        return DecisionSearch.Format(hits, query.Trim());
    }

    [McpServerTool(Name = "get_decision", ReadOnly = true)]
    [Description("A whole decision by its id (the one search_decisions returns): context, decision, why, alternatives, consequences, files and what the developer asked.")]
    public async Task<string> GetDecision([Description("The decision's id.")] string id) =>
        await store.FindAsync(id) is { } e ? DecisionSearch.Full(e) : $"There's no decision with id '{id}'.";

    [McpServerTool(Name = "list_explanations", ReadOnly = true)]
    [Description("A project's latest decisions, title and date only. To find those related to something, better search_decisions.")]
    public async Task<string> ListExplanations(
        [Description("Project name. Empty = all.")] string? project = null,
        [Description("Maximum results (10 by default).")] int limit = 10)
    {
        var items = await store.RecentSummariesAsync(project, Math.Clamp(limit, 1, 200));
        return items.Count == 0 ? "No explanations yet." : string.Join('\n', items);
    }

    private string? UserAgent()
    {
        var ua = http.HttpContext?.Request.Headers.UserAgent.ToString();
        return string.IsNullOrWhiteSpace(ua) ? null : ua.Split(' ')[0];
    }
}
