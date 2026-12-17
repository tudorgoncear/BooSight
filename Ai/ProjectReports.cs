using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Boo.Ai;

/// <summary>A tool report (explain the project, review the code…): the Markdown text and when it was made.</summary>
public sealed record ProjectReport(string Tool, string Markdown, DateTime CreatedAt, string? Model);

/// <summary>
/// Reports on the Tools screen: Claude Code looks at the project read-only (it can't change anything,
/// no MCP tools) and answers in Markdown, shown on the screen itself. The last one for each tool
/// and project is saved so it can be viewed again without spending again.
/// </summary>
public static class ProjectReports
{
    private static string CacheDir(string root)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\').ToLowerInvariant())));
        return global::Boo.Services.AppPaths.In("reports",
            $"{new DirectoryInfo(root).Name}-{hash[..12]}");
    }

    private static string CacheFile(string root, string tool) => Path.Combine(CacheDir(root), tool + ".json");

    /// <summary>The last saved report for this tool in this project, or null.</summary>
    public static ProjectReport? Load(string root, string tool)
    {
        try
        {
            var file = CacheFile(root, tool);
            return File.Exists(file) ? JsonSerializer.Deserialize<ProjectReport>(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }

    /// <summary>Asks Claude Code for the report (takes one or several minutes and uses the subscription).</summary>
    public static async Task<ProjectReport> RunAsync(string root, string tool, string prompt, string? model, string? effort,
        Action<string> progress, CancellationToken ct, IReadOnlyList<string>? extras = null)
    {
        extras ??= [];
        var exe = ClaudeCodeProvider.Locate() ?? throw new InvalidOperationException(Loc.T("This tool needs Claude Code (install it from “Agents…”)."));
        var args = new List<string> { "-p", "--permission-mode", "plan", "--strict-mcp-config", "--output-format", "stream-json", "--verbose" };
        if (!string.IsNullOrEmpty(model)) { args.Add("--model"); args.Add(model); }
        if (!string.IsNullOrEmpty(effort)) { args.Add("--effort"); args.Add(effort); }
        foreach (var dir in extras) { args.Add("--add-dir"); args.Add(dir); }

        var full = Workspace.ProjectSpace.ReportNote(root, extras) + prompt + (Loc.IsEnglish ? "\n\nIt's only for reading in BooSight: don't change any file. Answer in English, in Markdown " : "\n\nIt's only for reading in BooSight: don't change any file. Answer in Spanish, in Markdown ") +
                   Loc.T("(## headings, lists, `code` and `folder/file:line` paths), with no preamble or sign-off.");
        string? result = null, failure = null;
        await ProcessRunner.RunAsync(exe, args, root, full, line =>
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                switch (ClaudeCodeProvider.Str(r, "type"))
                {
                    case "assistant" when r.TryGetProperty("message", out var m) && m.TryGetProperty("content", out var c):
                        foreach (var b in c.EnumerateArray())
                            if (ClaudeCodeProvider.Str(b, "type") == "tool_use")
                                progress(ArchitectureAnalyzer.ToolText(ClaudeCodeProvider.Str(b, "name"), b.TryGetProperty("input", out var i) ? i : default, root));
                        break;
                    case "result":
                        result = ClaudeCodeProvider.Str(r, "result");
                        // A usage limit or an expired session also arrive as «result»: they aren't saved as a report.
                        if (r.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True)
                            failure = string.IsNullOrWhiteSpace(result) ? Loc.T("Claude Code finished with an error.") : result;
                        break;
                }
            }
            catch (JsonException) { }
        }, ct);

        if (failure is not null) throw new InvalidOperationException(failure);
        if (string.IsNullOrWhiteSpace(result)) throw new InvalidOperationException(Loc.T("Claude Code returned nothing. Are you signed in?"));
        var report = new ProjectReport(tool, result.Trim(), DateTime.Now, model);
        Directory.CreateDirectory(CacheDir(root));
        await File.WriteAllTextAsync(CacheFile(root, tool), JsonSerializer.Serialize(report), ct);
        return report;
    }
}
