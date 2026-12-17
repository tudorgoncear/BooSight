using System.ComponentModel;
using System.Text.Json.Nodes;
using System.Windows;
using Boo.Workspace;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Boo.Server;

/// <summary>What a browser tool returns: text, and a screenshot if there is one.</summary>
public sealed record BrowserToolResult(string Text, byte[]? Image = null, string? Mime = null, bool IsError = false);

/// <summary>
/// BooSight's built-in browser (Tools → Browser), for any AI: it sees the same as the user (with the
/// chosen iPhone or iPad), goes to addresses, reloads, reads the console and queries the page. It uses the session the user
/// signed in to in that browser, so it gets into apps with a login without asking for credentials.
/// Claude Code and Codex use it over MCP (this class); API AIs, through <see cref="RunAsync"/>.
/// </summary>
[McpServerToolType]
public sealed class BrowserTools
{
    /// <summary>The names, to give them standing permission and for API AIs.</summary>
    public static readonly string[] Names = ["browser_screenshot", "browser_text", "browser_navigate", "browser_reload", "browser_console", "browser_eval", "browser_device"];

    private const string NoBrowser =
        "There's no page open in BooSight's browser. Ask the user to open it (🌐 button at the top right, " +
        "or Tools → Browser), or use browser_navigate with the app's address and it will open by itself.";

    /// <summary>A browser tool by name, with its arguments (on the UI thread).</summary>
    public static Task<BrowserToolResult> RunAsync(string tool, JsonObject a, string? project) =>
        Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            string S(string k) => a[k]?.ToString() ?? "";
            int I(string k, int def) => a[k] is JsonValue v && (v.TryGetValue<int>(out var i) || int.TryParse(v.ToString(), out i)) ? i : def;
            bool B(string k) => a[k] is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : bool.TryParse(v.ToString(), out var p) && p);

            if (tool == "browser_navigate")
            {
                if (BooBrowsers.Find(project) is not { } nav) return new BrowserToolResult("There's no project window open in BooSight.", IsError: true);
                var (ok, now) = await nav.NavigateAndWaitAsync(S("url"));
                if (!nav.HasPage) return new BrowserToolResult($"Couldn't open {S("url")}.", IsError: true);
                return await After(nav, B("captura"), ok ? $"Abierta {now}." : $"Loading {S("url")} didn't finish properly (see browser_console).");
            }

            if (BooBrowsers.Find(project) is not { HasPage: true } view) return new BrowserToolResult(NoBrowser, IsError: true);
            switch (tool)
            {
                case "browser_screenshot":
                    return await Shot(view, B("full_page"), "This is what the user sees.", S("detalle"), S("selector"));
                case "browser_text":
                    return new BrowserToolResult(await view.PageTextAsync(S("selector"), S("buscar"), I("max_chars", 2500)));
                case "browser_reload":
                    return await After(view, B("captura"), await view.ReloadAndWaitAsync() ? "Recargada." : "The reload didn't finish properly (see browser_console).");
                case "browser_console":
                {
                    bool onlyErrors = a["only_errors"] is null || B("only_errors");
                    var lines = view.ConsoleEntries(onlyErrors);
                    return new BrowserToolResult(lines.Count == 0
                        ? (onlyErrors ? "No errors or warnings in the console." : "The console is empty.")
                        : string.Join("\n", lines));
                }
                case "browser_eval":
                    try { return new BrowserToolResult(await view.EvalAsync(S("script"))); }
                    catch (Exception ex) { return new BrowserToolResult("Error while running: " + ex.Message, IsError: true); }
                case "browser_device":
                    await view.SetDeviceAsync(S("device"), B("landscape"));
                    return await After(view, a["captura"] is null || B("captura"), "View changed."); // switching device is for looking at the design: with a screenshot
                default:
                    return new BrowserToolResult($"Herramienta desconocida: {tool}", IsError: true);
            }
        }).Task.Unwrap();

    private static async Task<BrowserToolResult> Shot(BrowserView view, bool fullPage, string intro, string? detail = null, string? selector = null)
    {
        byte[] bytes;
        string mime;
        try { (bytes, mime) = await view.CaptureAsync(fullPage, string.IsNullOrWhiteSpace(detail) ? null : detail, string.IsNullOrWhiteSpace(selector) ? null : selector); }
        catch (ArgumentException ex) { return new BrowserToolResult(ex.Message, IsError: true); }
        return new BrowserToolResult($"{intro}\nPage: {view.CurrentUrl}\nView: {view.DeviceDescription}", bytes, mime);
    }

    /// <summary>
    /// After opening or reloading: by default, the page as text (short), which costs very little; with <paramref name="capture"/>, the image.
    /// </summary>
    private static async Task<BrowserToolResult> After(BrowserView view, bool capture, string intro)
    {
        if (capture) return await Shot(view, false, intro);
        string text;
        try { text = await view.PageTextAsync(null, null, 800); }
        catch (Exception ex) { text = "(couldn't read the page: " + ex.Message + ")"; }
        return new BrowserToolResult($"{intro} View: {view.DeviceDescription}\n{text}\n\n(To see the design: browser_screenshot.)");
    }

    private static async Task<CallToolResult> Mcp(string tool, JsonObject args, string? project)
    {
        var r = await RunAsync(tool, args, project);
        var content = new List<ContentBlock> { new TextContentBlock { Text = r.Text } };
        if (r.Image is { } img) content.Add(ImageContentBlock.FromBytes(img, r.Mime ?? "image/png"));
        return new CallToolResult { Content = content, IsError = r.IsError };
    }

    // ── Descriptions (the same for MCP and for API AIs) ──
    public const string ScreenshotDesc = "Screenshot of what the user sees right now in BooSight's browser (the app they're testing, with the chosen iPhone/iPad). Use it to judge the DESIGN (colours, alignment, spacing). An image costs hundreds of tokens: to check that a text appears or that a button exists, use browser_text, which costs far less.";
    public const string TextDesc = "The page in BooSight's browser as text: headings, buttons (and whether they're disabled), links, fields with their value, checkboxes and the visible text, in order. For checks that don't need to see the design (something appears, a button exists, what a field says, what error shows), instead of browser_screenshot.";
    public const string NavigateDesc = "Opens an address in BooSight's browser (localhost:7217, https://…, or the path of a project .html) and returns the page as text (with captura=true, the image). If the user is signed in in that browser, it uses that session.";
    public const string ReloadDesc = "Reloads the page in BooSight's browser (for example after building) and returns the page as text (with captura=true, the image).";
    public const string ConsoleDesc = "The latest from BooSight's browser console: JavaScript errors, warnings, network failures and whatever the page logs.";
    public const string EvalDesc = "Runs JavaScript in the page in BooSight's browser and returns the result (JSON): to query the DOM, computed styles, sizes or state, or to click/type when testing something. It uses the user's session: don't submit forms or delete real data unless asked.";
    public const string DeviceDesc = "Changes how the page looks in BooSight's browser: pantalla (the user's screen, as in their browser), escritorio or monitor (Full HD 1920 × 1080), portatil (1440 × 900), ajustada (the width of BooSight's panel), ipad (tablet, 820 × 1180) or iphone (phone, 393 × 852); simulated as the device (screen, density, iOS Safari and touch), and returns the screenshot. Use it to check responsive design on tablet and phone. The user sees it change.";
    private const string ProjectDesc = "Project name (if several are open in BooSight). Empty = the last used.";

    private const string DetailDesc = "baja (640 px, just enough to see the layout) | normal (800 px, default) | alta (1600 px, for fine details like borders or small text).";
    private const string ShotSelectorDesc = "CSS selector to capture only that part (e.g. '#cart', 'header'): much cheaper than the whole page. Empty = what's visible.";
    private const string CaptureDesc = "true = also returns the screenshot (costs hundreds of tokens). By default, the page as text.";

    [McpServerTool(Name = "browser_screenshot", ReadOnly = true), Description(ScreenshotDesc)]
    public static Task<CallToolResult> Screenshot(
        [Description("true = the whole page (up to 6000 px tall); false = only what's visible.")] bool full_page = false,
        [Description(DetailDesc)] string detalle = "normal",
        [Description(ShotSelectorDesc)] string? selector = null,
        [Description(ProjectDesc)] string? project = null) =>
        Mcp("browser_screenshot", new JsonObject { ["full_page"] = full_page, ["detalle"] = detalle, ["selector"] = selector }, project);

    [McpServerTool(Name = "browser_text", ReadOnly = true), Description(TextDesc)]
    public static Task<CallToolResult> Text(
        [Description("CSS selector to look at only one part (e.g. 'form', '#cart'). Empty = the whole page.")] string? selector = null,
        [Description("A text you want to check: says how many times it appears in the visible part.")] string? buscar = null,
        [Description("Maximum characters (2500 by default).")] int max_chars = 2500,
        [Description(ProjectDesc)] string? project = null) =>
        Mcp("browser_text", new JsonObject { ["selector"] = selector, ["buscar"] = buscar, ["max_chars"] = max_chars }, project);

    [McpServerTool(Name = "browser_navigate"), Description(NavigateDesc)]
    public static Task<CallToolResult> Navigate([Description("Address or path.")] string url, [Description(CaptureDesc)] bool captura = false,
        [Description(ProjectDesc)] string? project = null) =>
        Mcp("browser_navigate", new JsonObject { ["url"] = url, ["captura"] = captura }, project);

    [McpServerTool(Name = "browser_reload"), Description(ReloadDesc)]
    public static Task<CallToolResult> Reload([Description(CaptureDesc)] bool captura = false, [Description(ProjectDesc)] string? project = null) =>
        Mcp("browser_reload", new JsonObject { ["captura"] = captura }, project);

    [McpServerTool(Name = "browser_console", ReadOnly = true), Description(ConsoleDesc)]
    public static Task<CallToolResult> Console([Description("true = only errors and warnings.")] bool only_errors = true, [Description(ProjectDesc)] string? project = null) =>
        Mcp("browser_console", new JsonObject { ["only_errors"] = only_errors }, project);

    [McpServerTool(Name = "browser_eval"), Description(EvalDesc)]
    public static Task<CallToolResult> Eval(
        [Description("JavaScript expression; its value is returned (e.g. getComputedStyle(document.querySelector('h1')).fontSize).")] string script,
        [Description(ProjectDesc)] string? project = null) =>
        Mcp("browser_eval", new JsonObject { ["script"] = script }, project);

    [McpServerTool(Name = "browser_device"), Description(DeviceDesc)]
    public static Task<CallToolResult> Device([Description("pantalla | escritorio | portatil | ipad | iphone | ajustada")] string device, [Description("true = en horizontal.")] bool landscape = false,
        [Description(ProjectDesc)] string? project = null) =>
        Mcp("browser_device", new JsonObject { ["device"] = device, ["landscape"] = landscape }, project);
}
