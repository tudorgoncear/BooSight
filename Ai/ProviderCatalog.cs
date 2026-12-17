using System.Net.Http;
using System.Text;
using System.Text.Json;
using Boo.Services;

namespace Boo.Ai;

/// <summary>Finds which AIs can be talked to on this PC.</summary>
public static class ProviderCatalog
{
    private const string OllamaUrl = "http://localhost:11434";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    private static (DateTime At, Task<List<ProviderOption>> Task)? _prefetched;

    /// <summary>Look for them now, in the background, so the first project you open has them right away.</summary>
    public static void Prefetch(SettingsStore settings, ExplanationStore store) =>
        _prefetched ??= (DateTime.Now, DiscoverFreshAsync(settings, store));

    /// <summary>This PC's AIs. If they were looked up recently in the background, those (once); otherwise, look them up now.</summary>
    public static Task<List<ProviderOption>> DiscoverAsync(SettingsStore settings, ExplanationStore store)
    {
        var pre = _prefetched;
        _prefetched = null;
        return pre is { } p && DateTime.Now - p.At < TimeSpan.FromMinutes(10) && !p.Task.IsFaulted
            ? p.Task : DiscoverFreshAsync(settings, store);
    }

    private static async Task<List<ProviderOption>> DiscoverFreshAsync(SettingsStore settings, ExplanationStore store)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { return await DiscoverCoreAsync(settings, store); }
        finally { Perf.Took(Loc.T("look for the installed AIs"), clock.ElapsedMilliseconds); }
    }

    private static async Task<List<ProviderOption>> DiscoverCoreAsync(SettingsStore settings, ExplanationStore store)
    {
        var list = new List<ProviderOption>();

        // All at once: each lookup waits on disk or network, and one after another they added up to seconds.
        var claudeAt = Task.Run(ClaudeCodeProvider.Locate);
        var codexAt = Task.Run(CodexProvider.Locate);
        var ollama = OllamaChatModelsAsync();

        if (await claudeAt is { } claude)
            list.Add(new(Loc.T("Claude Code"), Loc.T("Agent"), Loc.T("Edits the code itself with your Claude session. Explains in BooSight if the project is connected."),
                () => new ClaudeCodeProvider(claude, settings.Current.Port)));

        if (await codexAt is { } codex)
            list.Add(new(Loc.T("Codex"), Loc.T("Agent · experimental"), Loc.T("Codex CLI with your OpenAI session."),
                () => new CodexProvider(codex, settings.Current.Port)));

        // Terminal agents: the ones you configured plus any known ones that are installed.
        var configured = settings.Current.CliAgents.Where(a => a.Command.Length > 0).ToList();
        var detected = CliAgentPresets.All
            .Where(p => p.Command.Length > 0 && !configured.Any(c => string.Equals(c.Command, p.Command, StringComparison.OrdinalIgnoreCase)));
        // Codex has its own adapter (above): it isn't duplicated as a generic agent.
        var agents = configured.Concat(detected)
            .Where(a => !string.Equals(System.IO.Path.GetFileNameWithoutExtension(a.Command.Trim()), "codex", StringComparison.OrdinalIgnoreCase))
            .Select(a => (Agent: a, Exe: Task.Run(() => GenericCliProvider.Resolve(a.Command))))
            .ToList();
        foreach (var (agent, exeAt) in agents)
        {
            var a = agent;
            if (await exeAt is not { } exe) continue;
            var command = System.IO.Path.GetFileNameWithoutExtension(a.Command).ToLowerInvariant();
            bool selectable = GenericCliProvider.ModelFlagFor(a).Length > 0;
            list.Add(new(a.Name, Loc.T("Agent (terminal)"),
                Loc.F("{0} on your PC. BooSight shows you what it answers and the files it changes.", a.Command),
                () => new GenericCliProvider(a, exe))
            {
                ModelKey = selectable ? $"cli:{a.Command}:{a.Name}" : null,
                AllowCustomModel = selectable,
                Models = a.Models.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(GenericCliProvider.ValidModel).ToArray(),
                DiscoverModels = selectable && command is ("opencode" or "cursor-agent")
                    ? root => GenericCliProvider.DiscoverModelsAsync(exe, root, command == "cursor-agent") : null
            });
        }

        var localModels = await ollama;
        foreach (var model in localModels)
            list.Add(new($"Ollama · {model}", Loc.T("Local model"), Loc.T("Model on your PC. BooSight gives it tools to read and edit files; it doesn't run commands."),
                () => new OpenAiCompatibleProvider($"Ollama · {model}", OllamaUrl + "/v1", null, model, store, () => settings.Current))
            { ModelKey = $"ollama:{model}", DefaultModel = model, Models = localModels });

        foreach (var ep in settings.Current.ApiEndpoints.Where(e => e.BaseUrl.Length > 0 && e.Model.Length > 0))
        {
            var e = ep; // captura
            list.Add(new($"{e.Name} · {e.Model}", "API", Loc.T("Model through an API. BooSight gives it tools to read and edit files; it doesn't run commands."),
                () => new OpenAiCompatibleProvider($"{e.Name} · {e.Model}", e.BaseUrl, e.ApiKey, e.Model, store, () => settings.Current))
            {
                ModelKey = "api:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes($"{e.Name}|{e.BaseUrl}|{e.Model}"))),
                AllowCustomModel = true, DefaultModel = e.Model,
                Models = settings.Current.ApiEndpoints.Where(x => x.BaseUrl == e.BaseUrl && x.ApiKeyProtected == e.ApiKeyProtected)
                    .Select(x => x.Model).ToArray()
            });
        }

        return list;
    }

    /// <summary>Ollama models that can chat (drops the embedding ones).</summary>
    private static async Task<List<string>> OllamaChatModelsAsync()
    {
        // With Ollama not running, Windows takes ~2 s to give up connecting to a closed localhost port
        // (it retries over IPv6 and IPv4). The port is probed first with a short timeout.
        try
        {
            using var probe = new System.Net.Sockets.TcpClient();
            var connect = probe.ConnectAsync(System.Net.IPAddress.Loopback, 11434);
            // If the timeout wins, the connection ends up failing when the probe closes: observe it, so no unobserved error is left.
            _ = connect.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (await Task.WhenAny(connect, Task.Delay(300)) != connect || !probe.Connected) return [];
        }
        catch { return []; }

        try
        {
            using var tags = JsonDocument.Parse(await Http.GetStringAsync(OllamaUrl + "/api/tags"));
            var result = new List<string>();
            foreach (var m in tags.RootElement.GetProperty("models").EnumerateArray())
            {
                var name = m.GetProperty("name").GetString()!;
                if (await IsChatModelAsync(name)) result.Add(name);
            }
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return []; // Ollama isn't running
        }
    }

    private static async Task<bool> IsChatModelAsync(string model)
    {
        try
        {
            var resp = await Http.PostAsync(OllamaUrl + "/api/show",
                new StringContent(JsonSerializer.Serialize(new { model }), Encoding.UTF8, "application/json"));
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("capabilities", out var caps))
                return caps.EnumerateArray().Any(c => c.GetString() == "completion");
        }
        catch { /* versión antigua de Ollama: decidir por el nombre */ }

        return !(model.Contains("embed", StringComparison.OrdinalIgnoreCase)
                 || model.Contains("minilm", StringComparison.OrdinalIgnoreCase)
                 || model.StartsWith("bge", StringComparison.OrdinalIgnoreCase));
    }
}
