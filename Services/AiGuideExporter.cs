using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Boo.Models;

namespace Boo.Services;

/// <summary>
/// Generates the HTML file handed to an AI so it connects to BooSight.
/// It's filled with the current configuration (port, what to explain, rules), so it's never out of date.
/// A single self-contained file: fonts, icon and scripts are inside.
/// </summary>
public static partial class AiGuideExporter
{
    public const string DefaultFileName = "CONECTAR-BOOSIGHT.html";

    private const string IconSvg =
        """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64" aria-hidden="true" focusable="false"><path d="M8 33a24 24 0 0 1 48 0v18q-4 6.5-8 0t-8 0q-4 6.5-8 0t-8 0q-4 6.5-8 0t-8 0z" fill="#F2D541" stroke="#16181D" stroke-width="3" stroke-linejoin="round"/><ellipse cx="24" cy="31" rx="4.6" ry="6" fill="#16181D"/><ellipse cx="40" cy="31" rx="4.6" ry="6" fill="#16181D"/><circle cx="25.6" cy="28.4" r="1.6" fill="#fff"/><circle cx="41.6" cy="28.4" r="1.6" fill="#fff"/></svg>""";

    private const string CopyButton =
        """<button type="button" class="copy"><svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linejoin="round" aria-hidden="true"><rect x="5.5" y="5.5" width="8" height="8" rx="1.5"/><path d="M10.5 5.5v-2a1 1 0 0 0-1-1h-6a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2"/></svg><span class="idle">Copy</span><span class="done">Copied</span></button>""";

    private static readonly string[] ToolNames =
        ["explain_decision", "search_decisions", "get_decision", "save_handoff", "get_handoff", "get_pending_questions", "answer_question", "get_rules", "list_explanations"];

    public static void Export(AppSettings settings, string path) =>
        File.WriteAllText(path, Build(settings), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

    public static string Build(AppSettings s)
    {
        var port = s.Port;
        var baseUrl = $"http://localhost:{port}";

        var values = new Dictionary<string, string>
        {
            // Inside <script type="text/plain"> the only thing to avoid is "</script" appearing.
            ["PLAIN"] = AgentInstructions.PlainGuide(s).Replace("</", "<\\/"),
            ["FONTS"] = ReadResource("ai-guide.fonts.css"),
            ["FAVICON"] = Uri.EscapeDataString(IconSvg.Replace(" aria-hidden=\"true\" focusable=\"false\"", "")),
            ["ICON_SVG"] = IconSvg,
            ["COPY_BUTTON"] = CopyButton,
            ["BASE_URL"] = baseUrl,
            ["MCP_URL"] = E(AgentInstructions.McpUrl(port)),
            ["REST_URL"] = E(AgentInstructions.RestUrl(port)),
            ["CLAUDE_CMD"] = E(AgentInstructions.ClaudeCodeCommand(port)),
            ["MCP_JSON"] = E(AgentInstructions.McpJson(port)),
            ["CODEX_TOML"] = E(AgentInstructions.CodexToml(port)),
            ["CURSOR_JSON"] = E(AgentInstructions.CursorOnlyJson(port)),
            ["PROJECT_BLOCK"] = E(AgentInstructions.ProjectBlock(s)),
            ["EXAMPLE_JSON"] = E(AgentInstructions.ExampleJson),
            ["PWSH"] = E(AgentInstructions.PowerShellExample(port)),
            ["CURL"] = E(AgentInstructions.CurlExample(port)),
            ["WHAT_ITEMS"] = Items(s.WhatToExplain),
            ["RULE_ITEMS"] = Items(s.Rules),
            ["CATEGORIES"] = string.Join(", ", Categories.All.Select(c => $"<code>{c.Key}</code>")),
            ["DATE"] = E(DateTime.Now.ToString("MMMM d, yyyy 'at' HH:mm", CultureInfo.GetCultureInfo("en-US"))),
        };

        // A single pass: what is inserted is never interpreted as a marker again.
        return Token().Replace(ReadResource("ai-guide.template.html"),
            m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
    }

    /// <summary>Turns the Setup's free text (one line per point) into &lt;li&gt; elements.</summary>
    private static string Items(string text)
    {
        var sb = new StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = ListMarker().Replace(raw.Trim(), "");
            if (line.Length == 0) continue;

            var html = E(line);
            html = InlineCode().Replace(html, "<code>$1</code>");
            foreach (var tool in ToolNames)
                html = Regex.Replace(html, $@"(?<![\w>]){tool}(?![\w<])", $"<code>{tool}</code>");

            sb.Append("        <li>").Append(html).Append("</li>\n");
        }
        return sb.ToString().TrimEnd('\n');
    }

    // Only the essentials: accents stay as they are so the source is readable by the AI.
    private static string E(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    private static string ReadResource(string name)
    {
        var asm = typeof(AiGuideExporter).Assembly;
        var full = asm.GetManifestResourceNames().Single(n => n.EndsWith(name, StringComparison.Ordinal));
        using var reader = new StreamReader(asm.GetManifestResourceStream(full)!, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"\{\{([A-Z_]+)\}\}")]
    private static partial Regex Token();

    [GeneratedRegex(@"^(?:[-*•]|\d+[.)])\s+")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCode();
}
