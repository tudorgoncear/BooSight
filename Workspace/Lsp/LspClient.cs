using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Boo.Ai;

namespace Boo.Workspace.Lsp;

/// <summary>A suggestion from the language server, ready to display.</summary>
public sealed record LspCompletion(string Label, string InsertText, string? Detail, string? Documentation, string Kind, string SortKey)
{
    /// <summary>What has to be replaced (if the server says; otherwise, the typed word).</summary>
    public LspRange? ReplaceRange { get; init; }
    /// <summary>Other changes that go with the suggestion: almost always the «using»/«import» needed at the top.</summary>
    public IReadOnlyList<LspTextEdit>? ExtraEdits { get; init; }
}

/// <summary>
/// Minimal Language Server Protocol client: JSON-RPC over stdin/stdout with
/// Content-Length headers. Autocompletion, errors, go to definition, references, hover
/// information, rename and format (the last two in LspClient.Features.cs). Requests from the server are answered with empty values so it doesn't hang.
/// </summary>
public sealed partial class LspClient : IAsyncDisposable
{
    private readonly Process _proc;
    private readonly Stream _in;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private int _nextId;
    private readonly Task _reader;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Name { get; }
    public bool IsAlive => !_proc.HasExited;
    public HashSet<string> TriggerCharacters { get; } = [];
    /// <summary>The last error the server answered with.</summary>
    public string? LastError { get; private set; }

    private LspClient(string name, Process proc)
    {
        Name = name;
        _proc = proc;
        _in = proc.StandardInput.BaseStream;
        _reader = Task.Run(ReadLoopAsync);
        // stderr must be drained or some servers block when the buffer fills up.
        _ = Task.Run(async () => { try { while (await proc.StandardError.ReadLineAsync() is not null) { } } catch { } });
    }

    public static async Task<LspClient> StartAsync(string name, string exe, IEnumerable<string> args, string root, CancellationToken ct,
                                                   JsonNode? initializationOptions = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = ProcessRunner.FreshPath();

        var proc = Process.Start(psi) ?? throw new InvalidOperationException(Loc.F("Couldn't start {0}.", exe));
        var client = new LspClient(name, proc);

        var rootUri = ToUri(root);
        var initParams = new JsonObject
        {
            ["processId"] = Environment.ProcessId,
            ["rootUri"] = rootUri,
            ["rootPath"] = root,
            ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = rootUri, ["name"] = Path.GetFileName(root) }),
            ["clientInfo"] = new JsonObject { ["name"] = "BooSight" },
            ["capabilities"] = new JsonObject
            {
                ["textDocument"] = new JsonObject
                {
                    ["synchronization"] = new JsonObject { ["didSave"] = false, ["dynamicRegistration"] = false },
                    ["completion"] = new JsonObject
                    {
                        ["contextSupport"] = true,
                        ["completionItem"] = new JsonObject
                        {
                            ["snippetSupport"] = false,
                            ["documentationFormat"] = new JsonArray("plaintext", "markdown"),
                        },
                    },
                },
                ["workspace"] = new JsonObject { ["configuration"] = true, ["workspaceFolders"] = true },
            },
        };
        AddCapabilities((JsonObject)initParams["capabilities"]!["textDocument"]!, (JsonObject)initParams["capabilities"]!["workspace"]!);
        if (initializationOptions is not null) initParams["initializationOptions"] = initializationOptions;
        var init = await client.RequestAsync("initialize", initParams, TimeSpan.FromSeconds(60), ct);
        // Without a valid response at startup, the server is useless (e.g. TypeScript not finding «typescript»): notify.
        if (init is null)
        {
            await client.DisposeAsync();
            throw new InvalidOperationException(client.LastError ?? Loc.T("It didn't answer on start-up."));
        }
        client.ServerCapabilities = init?["capabilities"]?.DeepClone() as JsonObject;
#if DEBUG
        DevLastDiagnostics = (DevLastDiagnostics ?? "") + "\n   caps " + name + ": " + string.Join(",", client.ServerCapabilities?.Select(kv => kv.Key) ?? []) + " diag=" + client.ServerCapabilities?["diagnosticProvider"]?.ToJsonString();
#endif

        if (init?["capabilities"]?["completionProvider"]?["triggerCharacters"] is JsonArray triggers)
            foreach (var t in triggers) if (t?.GetValue<string>() is { Length: > 0 } s) client.TriggerCharacters.Add(s);

        await client.NotifyAsync("initialized", new JsonObject());
        client._ready.TrySetResult();
        return client;
    }

    public static string ToUri(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    // ───────────── Documents ─────────────

    public Task DidOpenAsync(string path, string languageId, int version, string text) =>
        NotifyAsync("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = ToUri(path), ["languageId"] = languageId, ["version"] = version, ["text"] = text },
        });

    public Task DidChangeAsync(string path, int version, string text) =>
        NotifyAsync("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = ToUri(path), ["version"] = version },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
        });

    public Task DidCloseAsync(string path) =>
        NotifyAsync("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = ToUri(path) } });

    public async Task<IReadOnlyList<LspCompletion>> CompletionAsync(string path, int line, int character, string? triggerChar, CancellationToken ct)
    {
        var context = triggerChar is null
            ? new JsonObject { ["triggerKind"] = 1 }
            : new JsonObject { ["triggerKind"] = 2, ["triggerCharacter"] = triggerChar };

        var result = await RequestAsync("textDocument/completion", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = ToUri(path) },
            ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
            ["context"] = context,
        }, TimeSpan.FromSeconds(8), ct);

        var items = result switch
        {
            JsonArray arr => arr,
            JsonObject obj when obj["items"] is JsonArray arr => arr,
            _ => [],
        };

        var list = new List<LspCompletion>(items.Count);
        foreach (var item in items.OfType<JsonObject>())
        {
            var label = item["label"]?.GetValue<string>();
            if (string.IsNullOrEmpty(label)) continue;

            var insert = item["textEdit"]?["newText"]?.GetValue<string>()
                         ?? item["insertText"]?.GetValue<string>()
                         ?? label;
            if (item["insertTextFormat"]?.GetValue<int>() == 2) insert = StripSnippet(insert);

            var doc = item["documentation"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                JsonObject o => o["value"]?.GetValue<string>(),
                _ => null,
            };

            list.Add(new LspCompletion(label, insert, item["detail"]?.GetValue<string>(), doc,
                KindName(item["kind"]?.GetValue<int>() ?? 0),
                item["sortText"]?.GetValue<string>() ?? label)
            {
                ReplaceRange = ParseRange(item["textEdit"]?["range"] ?? item["textEdit"]?["insert"]),
                ExtraEdits = item["additionalTextEdits"] is JsonArray extra ? TextEdits(extra) : null,
            });
        }
        return list.OrderBy(i => i.SortKey, StringComparer.Ordinal).ToList();
    }

    // ───────────── JSON-RPC ─────────────

    private async Task<JsonNode?> RequestAsync(string method, JsonNode @params, TimeSpan timeout, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        await using (timeoutCts.Token.Register(() => tcs.TrySetCanceled()))
        {
            try { return await tcs.Task; }
            finally { _pending.TryRemove(id, out _); }
        }
    }

    private Task NotifyAsync(string method, JsonNode @params) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = @params });

    private async Task SendAsync(JsonNode message)
    {
        var body = Encoding.UTF8.GetBytes(message.ToJsonString());
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await _writeLock.WaitAsync();
        try
        {
            await _in.WriteAsync(header);
            await _in.WriteAsync(body);
            await _in.FlushAsync();
        }
        catch (IOException) { /* el servidor se ha cerrado */ }
        finally { _writeLock.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        var stream = _proc.StandardOutput.BaseStream;
        try
        {
            while (true)
            {
                int length = -1;
                string? line;
                while ((line = await ReadHeaderLineAsync(stream)) is not null && line.Length > 0)
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(line["Content-Length:".Length..].Trim());
                if (line is null || length < 0) break;

                var buffer = new byte[length];
                int read = 0;
                while (read < length)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(read, length - read));
                    if (n == 0) return;
                    read += n;
                }
                Handle(JsonNode.Parse(buffer));
            }
        }
        catch (Exception) { /* proceso cerrado o salida rota: se deja de leer */ }
        finally
        {
            foreach (var p in _pending.Values) p.TrySetCanceled();
        }
    }

    private static async Task<string?> ReadHeaderLineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            int n = await s.ReadAsync(one);
            if (n == 0) return null;
            if (one[0] == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)one[0]);
        }
    }

    private void Handle(JsonNode? msg)
    {
        if (msg is not JsonObject obj) return;
        var hasId = obj["id"] is not null;
        var method = obj["method"]?.GetValue<string>();

        if (hasId && method is null)
        {
            // Response to one of our requests.
            if (obj["id"]?.GetValue<int>() is { } id && _pending.TryGetValue(id, out var tcs))
            {
#if DEBUG
                if (obj["error"] is not null) DevLastDiagnostics = (DevLastDiagnostics ?? "") + "\n   error " + Name + ": " + obj["error"]!.ToJsonString();
#endif
                if (obj["error"] is not null) { LastError = obj["error"]?["message"]?.ToString(); tcs.TrySetResult(null); }
                else tcs.TrySetResult(obj["result"]?.DeepClone());
            }
            return;
        }

        if (hasId && method is not null)
        {
            // Request from the server: answer with something empty and valid.
            // Tailwind needs an object (even if empty) for each section; the rest are fine with null (= defaults).
            JsonNode? result = method == "workspace/configuration" && obj["params"]?["items"] is JsonArray items
                ? new JsonArray(items.Select(_ => Name.StartsWith("Tailwind") ? (JsonNode?)new JsonObject() : null).ToArray())
                : null;
            _ = SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = obj["id"]!.DeepClone(), ["result"] = result });
        }
        // Notifications: code errors (publishDiagnostics). Logs and progress aren't used.
        if (!hasId && method is not null) OnNotification(method, obj["params"]);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_proc.HasExited)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await RequestAsync("shutdown", new JsonObject(), TimeSpan.FromSeconds(2), cts.Token); } catch { }
                await NotifyAsync("exit", new JsonObject());
                if (!_proc.WaitForExit(1500)) _proc.Kill(entireProcessTree: true);
            }
        }
        catch { /* ya terminó */ }
        _proc.Dispose();
    }

    // ───────────── Helpers ─────────────

    /// <summary>Strips snippet markers ($1, ${2:name}, $0) leaving the default text.</summary>
    private static string StripSnippet(string s) => Snippet().Replace(s, m => m.Groups["d"].Success ? m.Groups["d"].Value : "");

    [GeneratedRegex(@"\$\{\d+:(?<d>[^}]*)\}|\$\{\d+\}|\$\d+")]
    private static partial Regex Snippet();

    private static string KindName(int kind) => kind switch
    {
        2 => Loc.T("method"), 3 => Loc.T("function"), 4 => "constructor", 5 => Loc.T("field"), 6 => "variable", 7 => Loc.T("class"), 8 => Loc.T("interface"),
        9 => Loc.T("module"), 10 => Loc.T("property"), 12 => Loc.T("value"), 13 => "enum", 14 => Loc.T("keyword"), 15 => "snippet",
        17 => Loc.T("file"), 20 => Loc.T("enum member"), 21 => Loc.T("constant"), 22 => "struct", 23 => Loc.T("event"), 25 => Loc.T("type"),
        _ => "",
    };
}
