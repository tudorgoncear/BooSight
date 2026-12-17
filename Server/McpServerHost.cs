using Boo.Models;
using Boo.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace Boo.Server;

/// <summary>
/// Kestrel embedded in the WPF app. Exposes:
///   /mcp                 → MCP server (Streamable HTTP, stateless)
///   /api/explanations    → POST JSON for AIs without MCP support
/// Only listens on localhost.
/// </summary>
public sealed record HandoffInput(string Project, string? State, string? Pending, string[]? Files, string? Agent);

public sealed class McpServerHost : IAsyncDisposable
{
    private WebApplication? _app;

    public async Task StartAsync(ExplanationStore store, SettingsStore settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(settings.Current.Port));
        // Against «DNS rebinding»: a website posing as localhost arrives with its own Host («evil.com:5199»).
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";

        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(settings);
        builder.Services.AddHttpContextAccessor();

        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation { Name = AgentInstructions.ServerName, Version = "1.0.0" };
                o.ServerInstructions = AgentInstructions.ServerInstructions(settings.Current);
            })
            // Stateless: if you close and reopen the app, connected AIs keep working without reconnecting.
            .WithHttpTransport(o =>
            {
                o.Stateless = true;
                // Rules are read when each session connects: if you change them in BooSight, the next session already has the new ones.
                o.ConfigureSessionOptions = (_, options, _) =>
                {
                    options.ServerInstructions = AgentInstructions.ServerInstructions(settings.Current);
                    return Task.CompletedTask;
                };
            })
            .WithTools<ExplanationTools>()
            .WithTools<PermissionTools>()
            .WithTools<BrowserTools>()
            .WithTools<TerminalTools>();

        var app = builder.Build();

        // Only AIs and programs on this machine: a web page (even one open in your browser) can't use the
        // server. CLIs don't send Origin; browsers do, plus Sec-Fetch-Site («cross-site» from another site,
        // even in a plain <img>). Without this, any website could read your decisions or slip in a fake handoff.
        int port = settings.Current.Port;
        app.Use(async (ctx, next) =>
        {
            var origin = ctx.Request.Headers.Origin.ToString();
            var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
            bool foreignOrigin = origin.Length > 0 && !(Uri.TryCreate(origin, UriKind.Absolute, out var o)
                && o.Host is "localhost" or "127.0.0.1" or "[::1]" && o.Port == port);
            bool foreignSite = site.Length > 0 && site is not ("same-origin" or "none");
            if (foreignOrigin || foreignSite)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync(Loc.T("BooSight only accepts requests from programs on this computer."));
                return;
            }
            await next();
        });

        app.MapGet("/", () => Results.Text(
            // The guide for AIs checks that it answers exactly this text: keep it in sync.
            $"BooSight funcionando. MCP en {AgentInstructions.McpUrl(settings.Current.Port)}\n" +
            $"If you're an AI: read the full instructions at http://localhost:{settings.Current.Port}/api/guide\n",
            "text/plain; charset=utf-8"));
        app.MapMcp("/mcp");
        app.MapPost("/api/explanations", async (ExplanationInput input, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(input.Title) || string.IsNullOrWhiteSpace(input.Reasoning))
                return Results.BadRequest(new { error = Loc.T("title and reasoning are required") });

            var e = Explanation.Create(input, ctx.Request.Headers.UserAgent.ToString().Split(' ')[0]);
            await store.AddAsync(e);
            // New questions, in the same response (empty if none): no need to ask for them separately.
            var questions = await store.TakeNewQuestionsAsync(e.Project);
            return Results.Ok(new
            {
                id = e.Id,
                pendingQuestions = questions.Select(q => new { questionId = q.QuestionId, about = q.ExplanationTitle, project = q.Project, question = q.Question }),
            });
        });

        // ── Search decisions (same as search_decisions / get_decision) ──
        app.MapGet("/api/decisions/search", async (string? q, string? project, int? limit) =>
            Results.Text(string.IsNullOrWhiteSpace(q) ? "q is missing." :
                DecisionSearch.Format(await store.SearchAsync(project, q, Math.Clamp(limit ?? 8, 1, 30)), q.Trim()), "text/plain; charset=utf-8"));
        app.MapGet("/api/decisions/{id}", async (string id) =>
            await store.FindAsync(id) is { } e ? Results.Text(DecisionSearch.Full(e), "text/plain; charset=utf-8") : Results.NotFound());

        // ── Session handoff: Claude Code's SessionStart hook (after /clear or when compacting) asks for the latest one here.
        //    Plain text: what the hook writes goes as is into the new session. Empty if there's nothing new.
        app.MapGet("/api/handoff", (string? project) =>
            Results.Text(string.IsNullOrWhiteSpace(project) ? "" : Handoffs.TakeForNewSession(project), "text/plain; charset=utf-8"));
        app.MapPost("/api/handoff", (HandoffInput input, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(input.Project) || (string.IsNullOrWhiteSpace(input.State) && string.IsNullOrWhiteSpace(input.Pending)))
                return Results.BadRequest(new { error = Loc.T("project and (state or pending) are required") });
            Handoffs.Add(input.Project, input.State ?? "", input.Pending ?? "", input.Files, input.Agent ?? ctx.Request.Headers.UserAgent.ToString().Split(' ')[0]);
            return Results.Ok(new { saved = true });
        });

        // ── HTTP fallback: the same as the MCP tools, for AIs that don't have them loaded ──
        app.MapGet("/api/guide", () =>
            Results.Text(AgentInstructions.PlainGuide(settings.Current), "text/plain; charset=utf-8"));

        app.MapGet("/api/http", () =>
            Results.Text(AgentInstructions.HttpApiHelp(settings.Current.Port), "text/plain; charset=utf-8"));

        app.MapGet("/api/rules", () =>
            Results.Text(AgentInstructions.RulesNow(settings.Current), "text/plain; charset=utf-8"));

        app.MapGet("/api/explanations", async (string? project, int? limit) =>
            Results.Ok(await store.RecentSummariesAsync(project, Math.Clamp(limit ?? 10, 1, 200))));

        app.MapGet("/api/questions", async (string? project) =>
            Results.Ok(await store.TakePendingQuestionsAsync(project)));

        app.MapPost("/api/questions/{id}/answer", async (string id, AnswerInput body) =>
            string.IsNullOrWhiteSpace(body.Answer)
                ? Results.BadRequest(new { error = Loc.T("answer is required") })
                : await store.AnswerAsync(id, body.Answer)
                    ? Results.Ok(new { ok = true })
                    : Results.NotFound(new { error = Loc.F("There's no question with id '{0}'", id) }));

        await app.StartAsync();
        _app = app;
    }

    private sealed record AnswerInput(string? Answer);

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }
}
