using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Boo.Models;
using Boo.Services;
using Boo.Workspace;

namespace Boo.Ai;

/// <summary>
/// Any model with an OpenAI-compatible API (/v1/chat/completions with tool calling):
/// local Ollama, OpenAI, OpenRouter, DeepSeek, Groq, LM Studio…
/// Here BooSight acts as the agent: it gives the model tools to list, read, search and edit the project's files,
/// and to explain its decisions straight in BooSight. It doesn't run commands.
/// </summary>
public sealed class OpenAiCompatibleProvider(
    string name, string baseUrl, string? apiKey, string model, ExplanationStore store, Func<AppSettings> settings) : IAiProvider
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private const int MaxSteps = 30;

    private List<JsonNode> _history = [];

    public string Name => name;

    public void ResetConversation() => _history = [];

    // The full history (with tool calls), trimmed to the latest messages so it doesn't grow forever.
    public string? SaveState() =>
        _history.Count == 0 ? null : new JsonArray(_history.TakeLast(60).Select(m => m.DeepClone()).ToArray()).ToJsonString();

    public void LoadState(string? state)
    {
        _history = [];
        if (string.IsNullOrWhiteSpace(state)) return;
        try
        {
            if (JsonNode.Parse(state) is JsonArray arr)
            {
                var msgs = arr.Where(n => n is not null).Select(n => n!.DeepClone()).ToList();
                // A history can't start with a lone tool response: whatever is left cut off is dropped.
                while (msgs.Count > 0 && msgs[0]?["role"]?.GetValue<string>() is "tool") msgs.RemoveAt(0);
                _history = msgs;
            }
        }
        catch (JsonException) { /* estado de otra versión: se empieza de cero */ }
    }

    public async Task RunTurnAsync(TurnRequest req, IProgress<AgentEvent> events, CancellationToken ct)
    {
        var messages = new List<JsonNode> { Msg("system", SystemPrompt(req)) };
        messages.AddRange(_history.Select(m => m.DeepClone()));
        int userIndex = messages.Count;
        messages.Add(req.ImageList.Count == 0 ? Msg("user", req.Prompt) : UserWithImages(req.Prompt, req.ImageList));
        var started = DateTime.Now;
        long tokens = 0, tokensOut = 0, context = 0;
        var shotIndexes = new List<int>();

        for (int step = 0; step < MaxSteps; step++)
        {
            var body = new JsonObject
            {
                ["model"] = req.Model ?? model,
                ["messages"] = new JsonArray(messages.Select(m => m.DeepClone()).ToArray()),
                ["tools"] = Tools(req.Mode),
            };

            using var http = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (!string.IsNullOrWhiteSpace(apiKey)) http.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await Http.SendAsync(http, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                events.Report(new ErrorEvent(Loc.F("{0} answered {1}: {2}", name, (int)resp.StatusCode, Trim(text, 400))));
                return;
            }

            var parsed = JsonNode.Parse(text);
            // This call's tokens (prompt_tokens includes what came from cache, if the service says so).
            if (parsed?["usage"] is JsonObject usage)
            {
                long N(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;
                long cached = N(usage["prompt_tokens_details"]?["cached_tokens"]);
                var u = new UsageEvent(null, Math.Max(0, N(usage["prompt_tokens"]) - cached), N(usage["completion_tokens"]), cached, 0);
                tokens += u.Input;
                tokensOut += u.Output;
                context = u.Input + u.CacheRead;
                events.Report(u);
            }
            var message = parsed?["choices"]?[0]?["message"];
            if (message is null)
            {
                events.Report(new ErrorEvent(Loc.F("Unexpected answer from {0}: {1}", name, Trim(text, 300))));
                return;
            }

            // Stored exactly as returned so the history is valid on the next call.
            var assistant = new JsonObject { ["role"] = "assistant", ["content"] = message["content"]?.GetValue<string>() ?? "" };
            var toolCalls = message["tool_calls"] as JsonArray;
            if (toolCalls is { Count: > 0 }) assistant["tool_calls"] = toolCalls.DeepClone();
            messages.Add(assistant);

            if (message["content"]?.GetValue<string>() is { Length: > 0 } said)
                events.Report(new TextEvent(said.Trim()));

            if (toolCalls is not { Count: > 0 }) break;

            var shots = new List<(byte[] Bytes, string Mime)>(); // screenshots from BooSight's browser in this step
            foreach (var call in toolCalls)
            {
                var fn = call?["function"];
                var toolName = fn?["name"]?.GetValue<string>() ?? "";
                var argsText = fn?["arguments"] switch
                {
                    JsonValue v when v.TryGetValue<string>(out var s) => s,
                    JsonNode n => n.ToJsonString(), // Ollama sometimes returns an object instead of text
                    _ => "{}",
                };

                string result;
                try
                {
                    var args = JsonNode.Parse(string.IsNullOrWhiteSpace(argsText) ? "{}" : argsText) as JsonObject ?? [];
                    if (toolName.StartsWith("browser_", StringComparison.Ordinal))
                    {
                        var r = await Server.BrowserTools.RunAsync(toolName, args, req.ProjectName);
                        events.Report(new ActivityEvent(toolName switch
                        {
                            "browser_screenshot" => Loc.T("Looked at the BooSight browser"),
                            "browser_text" => Loc.T("Read the browser page"),
                            "browser_navigate" => Loc.F("Opened {0} in the browser", args["url"]),
                            "browser_reload" => Loc.T("Reloaded the browser"),
                            "browser_console" => Loc.T("Read the browser console"),
                            "browser_device" => Loc.F("Set the browser to {0}", args["device"]),
                            _ => Loc.T("Queried the browser page"),
                        }));
                        if (r.Image is { } img) shots.Add((img, r.Mime ?? "image/png"));
                        result = (r.IsError ? "ERROR: " : "") + r.Text + (r.Image is null ? "" : Loc.T("\n(The screenshot comes in the next message.)"));
                    }
                    else result = await RunToolAsync(toolName, args, req, events);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = "ERROR: " + ex.Message;
                    events.Report(new ActivityEvent(Loc.F("  ↳ failed {0}: {1}", toolName, ex.Message)));
                }

                messages.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = call?["id"]?.GetValue<string>() ?? toolName,
                    ["content"] = result,
                });
            }

            foreach (var (bytes, mime) in shots)
            {
                shotIndexes.Add(messages.Count);
                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = Loc.T("Screenshot of the BooSight browser:") },
                        new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{mime};base64,{Convert.ToBase64String(bytes)}" } },
                    },
                });
            }

            if (step == MaxSteps - 1)
                events.Report(new ErrorEvent(Loc.F("Stopped after {0} tool steps.", MaxSteps)));
        }

        // In the history the image stays as a text note: resending it every turn (and saving it in the
        // session) would weigh megabytes. The model already saw it and its answer about it does stay.
        if (req.ImageList.Count > 0)
            messages[userIndex] = Msg("user", req.Prompt + Loc.F("\n[{0} image(s) attached to this message]", req.ImageList.Count));
        foreach (var i in shotIndexes) messages[i] = Msg("user", Loc.T("[screenshot of the BooSight browser, already seen]"));
        _history = messages.Skip(1).ToList();
        events.Report(new DoneEvent($"{name} · {(DateTime.Now - started).TotalSeconds:0} s" +
            (context + tokensOut > 0 ? " · " + ClaudeCodeProvider.TokenSummary(context, tokens, tokensOut) : "")));
    }

    // ───────────────────────── Tools ─────────────────────────

    private async Task<string> RunToolAsync(string tool, JsonObject a, TurnRequest req, IProgress<AgentEvent> events)
    {
        string S(string k) => a[k]?.ToString() ?? "";
        var root = req.WorkingDirectory;
        bool canWrite = req.Mode != PermissionMode.ReadOnly;

        switch (tool)
        {
            case "list_files":
            {
                var dir = ProjectFiles.Resolve(root, S("path"), req.ExtraDirList);
                events.Report(new ActivityEvent(Loc.F("Listed {0}", ProcessRunner.Rel(dir, root))));
                var sb = new StringBuilder();
                foreach (var d in Directory.GetDirectories(dir).Where(d => !ProjectFiles.IgnoredDirs.Contains(Path.GetFileName(d))).Take(200))
                    sb.AppendLine(Path.GetRelativePath(root, d).Replace('\\', '/') + "/");
                foreach (var f in Directory.GetFiles(dir).Take(400))
                    sb.AppendLine(Path.GetRelativePath(root, f).Replace('\\', '/'));
                return sb.Length == 0 ? Loc.T("(empty)") : sb.ToString();
            }

            case "read_file":
            {
                var path = ProjectFiles.Resolve(root, S("path"), req.ExtraDirList);
                events.Report(new ActivityEvent(Loc.F("Read {0}", ProcessRunner.Rel(path, root))));
                var lines = await File.ReadAllLinesAsync(path);
                int from = Math.Max(1, a["start_line"]?.GetValue<int>() ?? 1);
                int to = Math.Min(lines.Length, a["end_line"]?.GetValue<int>() ?? Math.Min(lines.Length, from + 799));
                var sb = new StringBuilder();
                for (int i = from; i <= to; i++) sb.Append(i).Append('\t').AppendLine(lines[i - 1]);
                if (to < lines.Length) sb.AppendLine($"… ({lines.Length - to} more lines; use start_line to continue)");
                return sb.ToString();
            }

            case "search_text":
            {
                var query = S("query");
                events.Report(new ActivityEvent(Loc.F("Searched for “{0}”", query)));
                var sb = new StringBuilder();
                int hits = 0;
                foreach (var f in ProjectFiles.Enumerate(ProjectFiles.Resolve(root, S("path"), req.ExtraDirList)))
                {
                    if (new FileInfo(f).Length > 1_000_000) continue;
                    string[] lines;
                    try { lines = await File.ReadAllLinesAsync(f); } catch { continue; }
                    for (int i = 0; i < lines.Length && hits < 100; i++)
                        if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                        {
                            sb.AppendLine($"{Path.GetRelativePath(root, f).Replace('\\', '/')}:{i + 1}: {lines[i].Trim()}");
                            hits++;
                        }
                    if (hits >= 100) { sb.AppendLine("… (cortado en 100 resultados)"); break; }
                }
                return hits == 0 ? Loc.T("No results.") : sb.ToString();
            }

            case "write_file" when canWrite:
            {
                var path = ProjectFiles.Resolve(root, S("path"), req.ExtraDirList);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, S("content"), new UTF8Encoding(false));
                events.Report(new ActivityEvent(Loc.F("Wrote {0}", ProcessRunner.Rel(path, root))));
                return "OK";
            }

            case "edit_file" when canWrite:
            {
                var path = ProjectFiles.Resolve(root, S("path"), req.ExtraDirList);
                var oldText = S("old_string");
                var current = await File.ReadAllTextAsync(path);
                int first = current.IndexOf(oldText, StringComparison.Ordinal);
                if (oldText.Length == 0 || first < 0) return Loc.T("ERROR: old_string is not in the file. Read it again and copy the exact text.");
                if (current.IndexOf(oldText, first + 1, StringComparison.Ordinal) >= 0) return Loc.T("ERROR: old_string appears more than once. Include more lines of context.");
                var updated = current[..first] + S("new_string") + current[(first + oldText.Length)..];
                var bom = (await File.ReadAllBytesAsync(path)) is [0xEF, 0xBB, 0xBF, ..];
                await File.WriteAllTextAsync(path, updated, new UTF8Encoding(bom));
                events.Report(new ActivityEvent(Loc.F("Edited {0}", ProcessRunner.Rel(path, root))));
                return "OK";
            }

            case "write_file" or "edit_file":
                return Loc.T("ERROR: you are in “Read only” mode. Suggest the change as text instead of applying it.");

            case "explain_decision":
            {
                var input = new ExplanationInput(
                    req.ProjectName, S("title"), S("category"), a["context"]?.ToString(), S("decision"), S("reasoning"),
                    a["alternatives"]?.ToString(), a["tradeoffs"]?.ToString(),
                    (a["files"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToArray(),
                    a["codeSnippet"]?.ToString(), a["codeLanguage"]?.ToString(), name, a["layer"]?.ToString(),
                    Concepts: (a["concepts"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToArray());
                await store.AddAsync(Explanation.Create(input, name));
                events.Report(new ActivityEvent(Loc.F("Explained in BooSight: {0}", S("title"))));
                return Loc.T("Explanation saved.");
            }

            default:
                return Loc.F("ERROR: unknown tool '{0}'.", tool);
        }
    }

    private static JsonArray Tools(PermissionMode mode)
    {
        var tools = new JsonArray
        {
            Tool("list_files", Loc.T("Lists the folders and files of a project folder."),
                ("path", "string", Loc.T("Folder relative to the root. Empty = root."), false)),
            Tool("read_file", Loc.T("Reads a project file with line numbers."),
                ("path", "string", Loc.T("Path relative to the root."), true),
                ("start_line", "integer", Loc.T("First line (optional)."), false),
                ("end_line", "integer", Loc.T("Last line (optional)."), false)),
            Tool("search_text", Loc.T("Searches for text in the project files."),
                ("query", "string", Loc.T("Text to search for (case-insensitive)."), true),
                ("path", "string", Loc.T("Folder to search in. Empty = everything."), false)),
            Tool("explain_decision", Loc.T("Explains to the developer in BooSight a decision you just made. Use it after every relevant change."),
                ("title", "string", Loc.T("Short title of the decision."), true),
                ("category", "string", Categories.KeysForPrompt, true),
                ("layer", "string", Layers.KeysForPrompt, true),
                ("decision", "string", Loc.T("What you did."), true),
                ("reasoning", "string", Loc.T("WHY. The most important part."), true),
                ("context", "string", Loc.T("What problem there was."), false),
                ("alternatives", "string", Loc.T("What you ruled out and why."), false),
                ("tradeoffs", "string", "Consecuencias o costes.", false),
                ("codeSnippet", "string", Loc.T("Key snippet."), false),
                ("codeLanguage", "string", Loc.T("Language of the snippet."), false)),
        };

        // BooSight's built-in browser: see what the user sees, go to addresses, reload, console, query, device.
        tools.Add(Tool("browser_screenshot", Server.BrowserTools.ScreenshotDesc,
            ("full_page", "boolean", Loc.T("true = the whole page; false = only what's visible."), false),
            ("detalle", "string", "baja | normal | alta", false),
            ("selector", "string", Loc.T("CSS selector to capture only that part (cheaper). Empty = what's visible."), false)));
        tools.Add(Tool("browser_text", Server.BrowserTools.TextDesc,
            ("selector", "string", Loc.T("CSS selector of a part (empty = the whole page)."), false),
            ("buscar", "string", Loc.T("Text to check: how many times it appears."), false)));
        // Going to another address and, above all, running JavaScript in the browser (with your signed-in sessions) only when it's
        // allowed to do everything: with Claude Code those two ask; here there's no prompt, so they're limited by mode.
        if (mode != PermissionMode.ReadOnly)
        tools.Add(Tool("browser_navigate", Server.BrowserTools.NavigateDesc, ("url", "string", Loc.T("Address or path."), true),
            ("captura", "boolean", Loc.T("true = the image too."), false)));
        tools.Add(Tool("browser_reload", Server.BrowserTools.ReloadDesc, ("captura", "boolean", Loc.T("true = the image too."), false)));
        tools.Add(Tool("browser_console", Server.BrowserTools.ConsoleDesc, ("only_errors", "boolean", Loc.T("true = only errors and warnings."), false)));
        if (mode == PermissionMode.Full)
            tools.Add(Tool("browser_eval", Server.BrowserTools.EvalDesc, ("script", "string", Loc.T("JavaScript expression."), true)));
        tools.Add(Tool("browser_device", Server.BrowserTools.DeviceDesc,
            ("device", "string", "pantalla | escritorio | portatil | ipad | iphone | ajustada", true), ("landscape", "boolean", Loc.T("true = landscape."), false)));

        if (mode != PermissionMode.ReadOnly)
        {
            tools.Add(Tool("edit_file", Loc.T("Replaces an exact snippet of a file. old_string must appear exactly once."),
                ("path", "string", Loc.T("Path relative to the root."), true),
                ("old_string", "string", Loc.T("Exact text to replace."), true),
                ("new_string", "string", Loc.T("New text."), true)));
            tools.Add(Tool("write_file", Loc.T("Creates or overwrites a whole file."),
                ("path", "string", Loc.T("Path relative to the root."), true),
                ("content", "string", Loc.T("Full content."), true)));
        }
        return tools;
    }

    private static JsonObject Tool(string name, string description, params (string Name, string Type, string Desc, bool Required)[] ps)
    {
        var props = new JsonObject();
        foreach (var p in ps) props[p.Name] = new JsonObject { ["type"] = p.Type, ["description"] = p.Desc };
        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = description,
                ["parameters"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = new JsonArray(ps.Where(p => p.Required).Select(p => (JsonNode)p.Name).ToArray()),
                },
            },
        };
    }

    private string SystemPrompt(TurnRequest req) =>
        $"""
        You are a programming assistant working inside the project «{req.ProjectName}» ({req.WorkingDirectory}).
        Use the tools to look at the code before answering: don't make up files or APIs.
        {(req.ExtraDirList.Count == 0 ? "" : "The project also includes these folders (use them with those paths, e.g. in list_files): " +
            string.Join(", ", req.ExtraDirList.Select(d => Path.GetRelativePath(req.WorkingDirectory, d).Replace('\\', '/'))))}
        To change code use edit_file (small changes) or write_file (new files). You can't run commands.
        {(req.Mode == PermissionMode.ReadOnly ? "You are now in «Read only» mode: don't modify files, explain and suggest." : "")}
        {(Loc.IsEnglish ? "Answer in English, briefly and concretely." : "Answer in Spanish, briefly and concretely.")}

        After each relevant change call explain_decision to explain it to the developer.
        Developer's rules:
        {settings().Rules.Trim()}
        """;

    private static JsonObject Msg(string role, string content) => new() { ["role"] = role, ["content"] = content };

    /// <summary>Message with images in the OpenAI-compatible vision format (understood by OpenAI, OpenRouter, Ollama…).</summary>
    private static JsonObject UserWithImages(string text, IReadOnlyList<string> images)
    {
        var parts = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        foreach (var path in images)
            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = Workspace.Attachments.ToDataUri(path) },
            });
        return new JsonObject { ["role"] = "user", ["content"] = parts };
    }

    private static string Trim(string s, int max) =>
        Regex.Replace(s, @"\s+", " ") is var one && one.Length > max ? one[..max] + Loc.T("…") : Regex.Replace(s, @"\s+", " ");
}
