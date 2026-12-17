using System.IO;
using System.Text.Json.Nodes;

namespace Boo.Workspace.Lsp;

/// <summary>An LSP range: lines and columns from 0 (columns in UTF-16, like .NET strings).</summary>
public sealed record LspRange(int StartLine, int StartChar, int EndLine, int EndChar);
public sealed record LspLocation(string Path, LspRange Range);
public sealed record LspTextEdit(LspRange Range, string NewText);
/// <summary>An error or warning from the language server. Severity: 1 error, 2 warning, 3 information, 4 hint.</summary>
public sealed record LspDiagnostic(LspRange Range, int Severity, string Message, string? Source, string? Code);

/// <summary>
/// What the server knows besides autocompletion: errors (publishDiagnostics), go to definition, references,
/// hover information, rename and format.
/// </summary>
public sealed partial class LspClient
{
    /// <summary>The server sent a file's errors (the whole list: empty = there are none any more).</summary>
    public event Action<string, IReadOnlyList<LspDiagnostic>>? DiagnosticsPublished;

    /// <summary>What the server said it can do at startup.</summary>
    public JsonObject? ServerCapabilities { get; private set; }

    public bool Can(string capability) => ServerCapabilities?[capability] is { } v && !(v is JsonValue jv && jv.TryGetValue<bool>(out var b) && !b);

    /// <summary>What the server is told BooSight can do (added to initialize).</summary>
    private static void AddCapabilities(JsonObject textDocument, JsonObject workspace)
    {
        textDocument["diagnostic"] = new JsonObject { ["dynamicRegistration"] = false };
        textDocument["publishDiagnostics"] = new JsonObject { ["relatedInformation"] = false, ["versionSupport"] = false };
        textDocument["hover"] = new JsonObject { ["contentFormat"] = new JsonArray("markdown", "plaintext") };
        textDocument["definition"] = new JsonObject { ["linkSupport"] = true };
        textDocument["references"] = new JsonObject();
        textDocument["rename"] = new JsonObject { ["prepareSupport"] = false };
        textDocument["formatting"] = new JsonObject();
        workspace["workspaceEdit"] = new JsonObject { ["documentChanges"] = true };
    }

#if DEBUG
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> DevNotifications = new();
    public static string? DevLastDiagnostics;
#endif

    private void OnNotification(string method, JsonNode? p)
    {
#if DEBUG
        DevNotifications.AddOrUpdate(method, 1, (_, n) => n + 1);
        if (method is "window/logMessage" or "window/showMessage" && Name == "TypeScript") DevLastDiagnostics = (DevLastDiagnostics ?? "") + "\n   log: " + p?["message"]?.ToString()[..Math.Min(250, p?["message"]?.ToString().Length ?? 0)];
        if (method == "textDocument/publishDiagnostics") DevLastDiagnostics = (DevLastDiagnostics ?? "") + "\n   " + Name + ": " + (p?.ToJsonString() is { } j && j.Length > 300 ? j[..300] : p?.ToJsonString());
#endif
        if (method != "textDocument/publishDiagnostics" || p?["uri"]?.GetValue<string>() is not { } uri) return;
        Publish(uri, p["diagnostics"]);
    }

    internal async Task PullDiagnosticsAsync(string path, CancellationToken token)
    {
        if (ServerCapabilities?["diagnosticProvider"] is not JsonObject options) return;
        try
        {
            var uri = ToUri(path);
            var args = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
            if (options["identifier"] is { } identifier) args["identifier"] = identifier.DeepClone();
            var report = await RequestAsync("textDocument/diagnostic", args, TimeSpan.FromSeconds(15), token);
            if (!token.IsCancellationRequested && report?["items"] is JsonArray items) Publish(uri, items);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Services.BooLog.Error("LSP diagnostic", ex); }
    }

    private void Publish(string uri, JsonNode? diagnostics)
    {
        var list = new List<LspDiagnostic>();
        if (diagnostics is JsonArray arr)
            foreach (var d in arr.OfType<JsonObject>())
            {
                if (ParseRange(d["range"]) is not { } r) continue;
                var code = d["code"] switch { JsonValue v => v.ToString(), _ => null };
                list.Add(new LspDiagnostic(r, d["severity"]?.GetValue<int>() ?? 1, d["message"]?.GetValue<string>() ?? "",
                    d["source"]?.GetValue<string>(), code));
            }
        try { DiagnosticsPublished?.Invoke(FromUri(uri), list); } catch { /* quien escucha no debe tumbar la lectura */ }
    }

    public static string FromUri(string uri)
    {
        try { return Path.GetFullPath(new Uri(uri).LocalPath); }
        catch (UriFormatException) { return uri; }
    }

    private static LspRange? ParseRange(JsonNode? r)
    {
        if (r?["start"] is not JsonObject s || r["end"] is not JsonObject e) return null;
        return new LspRange(s["line"]?.GetValue<int>() ?? 0, s["character"]?.GetValue<int>() ?? 0,
                            e["line"]?.GetValue<int>() ?? 0, e["character"]?.GetValue<int>() ?? 0);
    }

    private static JsonObject Position(string path, int line, int character) => new()
    {
        ["textDocument"] = new JsonObject { ["uri"] = ToUri(path) },
        ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
    };

    // ───────────── Navigate ─────────────

    public async Task<IReadOnlyList<LspLocation>> DefinitionAsync(string path, int line, int character, CancellationToken ct) =>
        Locations(await RequestAsync("textDocument/definition", Position(path, line, character), TimeSpan.FromSeconds(10), ct));

    public async Task<IReadOnlyList<LspLocation>> ReferencesAsync(string path, int line, int character, CancellationToken ct)
    {
        var p = Position(path, line, character);
        p["context"] = new JsonObject { ["includeDeclaration"] = true };
        return Locations(await RequestAsync("textDocument/references", p, TimeSpan.FromSeconds(20), ct));
    }

    /// <summary>Location, Location[] o LocationLink[].</summary>
    private static List<LspLocation> Locations(JsonNode? result)
    {
        var list = new List<LspLocation>();
        IEnumerable<JsonNode?> items = result switch { JsonArray a => a, JsonObject o => [o], _ => [] };
        foreach (var item in items.OfType<JsonObject>())
        {
            var uri = item["uri"]?.GetValue<string>() ?? item["targetUri"]?.GetValue<string>();
            var range = ParseRange(item["range"] ?? item["targetSelectionRange"] ?? item["targetRange"]);
            if (uri is not null && range is not null) list.Add(new LspLocation(FromUri(uri), range));
        }
        return list;
    }

    /// <summary>The info text for what's under the mouse (Markdown or text), or null.</summary>
    public async Task<string?> HoverAsync(string path, int line, int character, CancellationToken ct)
    {
        var r = await RequestAsync("textDocument/hover", Position(path, line, character), TimeSpan.FromSeconds(6), ct);
        static string? One(JsonNode? n) => n switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            JsonObject o when o["value"]?.GetValue<string>() is { } val => o["language"] is not null ? $"```\n{val}\n```" : val,
            _ => null,
        };
        var text = r?["contents"] switch
        {
            JsonArray arr => string.Join("\n\n", arr.Select(One).Where(s => !string.IsNullOrWhiteSpace(s))),
            var n => One(n),
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    // ───────────── Change ─────────────

    /// <summary>Rename the symbol: the changes per file (null if the server can't).</summary>
    public async Task<Dictionary<string, List<LspTextEdit>>?> RenameAsync(string path, int line, int character, string newName, CancellationToken ct)
    {
        var p = Position(path, line, character);
        p["newName"] = newName;
        var r = await RequestAsync("textDocument/rename", p, TimeSpan.FromSeconds(20), ct);
        if (r is not JsonObject edit) return null;
        var result = new Dictionary<string, List<LspTextEdit>>(StringComparer.OrdinalIgnoreCase);
        void Add(string uri, JsonNode? edits)
        {
            if (edits is not JsonArray arr) return;
            var file = FromUri(uri);
            if (!result.TryGetValue(file, out var list)) result[file] = list = [];
            list.AddRange(TextEdits(arr));
        }
        if (edit["changes"] is JsonObject changes)
            foreach (var (uri, edits) in changes) Add(uri, edits);
        if (edit["documentChanges"] is JsonArray docs)
            foreach (var d in docs.OfType<JsonObject>())
                if (d["textDocument"]?["uri"]?.GetValue<string>() is { } uri) Add(uri, d["edits"]);
        return result;
    }

    public async Task<IReadOnlyList<LspTextEdit>> FormattingAsync(string path, int tabSize, bool insertSpaces, CancellationToken ct)
    {
        var r = await RequestAsync("textDocument/formatting", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = ToUri(path) },
            ["options"] = new JsonObject { ["tabSize"] = tabSize, ["insertSpaces"] = insertSpaces, ["trimTrailingWhitespace"] = true, ["insertFinalNewline"] = true },
        }, TimeSpan.FromSeconds(15), ct);
        return r is JsonArray arr ? TextEdits(arr) : [];
    }

    private static List<LspTextEdit> TextEdits(JsonArray arr)
    {
        var list = new List<LspTextEdit>();
        foreach (var e in arr.OfType<JsonObject>())
            if (ParseRange(e["range"]) is { } r) list.Add(new LspTextEdit(r, e["newText"]?.GetValue<string>() ?? ""));
        return list;
    }
}
