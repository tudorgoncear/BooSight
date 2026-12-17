using System.IO;
using System.Text.Json;
using System.Windows;

namespace Boo.Workspace;

/// <summary>
/// What the AI can do with BooSight's browser (browser_* MCP tools): see the same as the user
/// (screenshot with the chosen device), go to an address, reload, read the console and query the page.
/// Uses the session the user signed in to in this browser. All on the UI thread.
/// </summary>
public partial class BrowserView
{
    private TaskCompletionSource<bool>? _navigation;
    private readonly List<string> _console = [];
    private const int MaxConsole = 300;

    public string Root => _vm.Root;
    public bool HasPage => _webReady && Web.Visibility == Visibility.Visible && Web.Source is not null;
    /// <summary>For the AI: pages on disk, with their path (the one it understands and can request again).</summary>
    public string? CurrentUrl => HasPage ? LocalPathOf(Web.Source!) ?? Web.Source!.AbsoluteUri : null;

    /// <summary>«iPhone 15 · 393 × 852 (device)», «desktop · 1400 px»…</summary>
    public string DeviceDescription
    {
        get
        {
            if (_device is null) return Loc.F("fitted by hand · {0:0} × {1:0} px", Frame.ActualWidth, Frame.ActualHeight);
            var (w, h) = _landscape ? (_device.Height, _device.Width) : (_device.Width, _device.Height);
            if (_device.Desktop) return Loc.F("{0} · {1} × {2} (desktop screen, shrunk to fit)", _device.Name, w, h);
            return _emulate ? Loc.F("{0}{1} · {2} × {3} (simulated like the device)", _device.Name, (_landscape ? Loc.T(" in landscape") : ""), w, h)
                            : Loc.F("{0} · width only ({1} px)", _device.Name, w);
        }
    }

    /// <summary>Called when the browser is ready: console and end of each load.</summary>
    private async Task HookAgentAsync()
    {
        var core = Web.CoreWebView2;
        core.NavigationCompleted += (_, e) =>
        {
            _navigation?.TrySetResult(e.IsSuccess);
            if (!e.IsSuccess) AddConsole("error", Loc.F("Couldn't load the page ({0}).", e.WebErrorStatus));
        };
        core.NavigationStarting += (_, e) => AddConsole("nav", "→ " + e.Uri);
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");
            await core.CallDevToolsProtocolMethodAsync("Log.enable", "{}");
            core.GetDevToolsProtocolEventReceiver("Runtime.consoleAPICalled").DevToolsProtocolEventReceived += (_, e) =>
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                var level = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() ?? "log" : "log";
                var parts = doc.RootElement.TryGetProperty("args", out var args)
                    ? args.EnumerateArray().Select(a => a.TryGetProperty("value", out var v) ? v.ToString()
                        : a.TryGetProperty("description", out var d) ? d.GetString() : a.TryGetProperty("type", out var ty) ? ty.GetString() : "")
                    : [];
                AddConsole(level, string.Join(" ", parts));
            };
            core.GetDevToolsProtocolEventReceiver("Runtime.exceptionThrown").DevToolsProtocolEventReceived += (_, e) =>
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                var d = doc.RootElement.GetProperty("exceptionDetails");
                var text = d.TryGetProperty("exception", out var ex) && ex.TryGetProperty("description", out var desc) ? desc.GetString()
                         : d.TryGetProperty("text", out var tx) ? tx.GetString() : Loc.T("Exception");
                AddConsole("error", text ?? Loc.T("Exception"));
            };
            core.GetDevToolsProtocolEventReceiver("Log.entryAdded").DevToolsProtocolEventReceived += (_, e) =>
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                var entry = doc.RootElement.GetProperty("entry");
                var level = entry.TryGetProperty("level", out var l) ? l.GetString() ?? "info" : "info";
                var text = entry.TryGetProperty("text", out var t) ? t.GetString() : "";
                var url = entry.TryGetProperty("url", out var u) ? " " + u.GetString() : "";
                AddConsole(level, text + url);
            };
        }
        catch (Exception ex) { Services.BooLog.Error("browser console", ex); }
    }

    private void AddConsole(string level, string text)
    {
        lock (_console)
        {
            _console.Add($"[{DateTime.Now:HH:mm:ss}] {level}: {text.Trim()}");
            if (_console.Count > MaxConsole) _console.RemoveAt(0);
        }
    }

    public IReadOnlyList<string> ConsoleEntries(bool onlyErrors)
    {
        lock (_console)
            return _console.Where(l => !onlyErrors || l.Contains("] error:") || l.Contains("] warning:") || l.Contains("] assert:")).TakeLast(80).ToList();
    }

    /// <summary>Goes to that address (opens the browser if needed) and waits for it to load (30 s max).</summary>
    public async Task<(bool Ok, string Url)> NavigateAndWaitAsync(string input)
    {
        EnsureVisible();
        _navigation?.TrySetResult(false);
        var waiting = _navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Navigate(input);
        var done = await Task.WhenAny(waiting.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        await Task.Delay(400); // let it finish painting
        return (_navigation == waiting && done == waiting.Task && waiting.Task.Result, CurrentUrl ?? input);
    }

    public async Task<bool> ReloadAndWaitAsync()
    {
        if (!HasPage) return false;
        _navigation?.TrySetResult(false);
        var waiting = _navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!TryReloadPage()) { waiting.TrySetResult(false); return false; }
        var done = await Task.WhenAny(waiting.Task, Task.Delay(TimeSpan.FromSeconds(30)));
        await Task.Delay(400);
        return _navigation == waiting && done == waiting.Task && waiting.Task.Result;
    }

    /// <summary>
    /// The page as text instead of an image: headings, buttons, links, fields with their value and the visible text, in the
    /// order they appear. To check that something shows up or that a button exists it costs tens of times less than a
    /// screenshot. Only what's visible (hidden with CSS, aria-hidden or zero size doesn't appear). <paramref name="find"/>: counts
    /// how many times that text appears.
    /// </summary>
    public async Task<string> PageTextAsync(string? selector, string? find, int maxChars)
    {
        EnsureVisible();
        var script = PageTextJs
            .Replace("__SEL__", JsonSerializer.Serialize(string.IsNullOrWhiteSpace(selector) ? null : selector))
            .Replace("__FIND__", JsonSerializer.Serialize(string.IsNullOrWhiteSpace(find) ? null : find))
            .Replace("__MAX__", Math.Clamp(maxChars, 300, 30000).ToString());
        var json = await Web.CoreWebView2.ExecuteScriptAsync(script);
        return JsonSerializer.Deserialize<string>(json) ?? "";
    }

    private const string PageTextJs = """
        (() => {
          const SEL = __SEL__, FIND = __FIND__, MAX = __MAX__;
          const root = SEL ? document.querySelector(SEL) : document.body;
          if (!root) return 'There is no element with the selector ' + SEL + '.';
          const clean = s => (s || '').replace(/\s+/g, ' ').trim();
          const vis = el => {
            if (el.closest('[aria-hidden="true"],[hidden]')) return false;
            const s = getComputedStyle(el);
            if (s.display === 'none' || s.visibility === 'hidden' || s.opacity === '0') return false;
            const r = el.getBoundingClientRect();
            return r.width > 0 && r.height > 0 || s.display === 'contents';
          };
          const label = el => clean(el.getAttribute('aria-label') || (el.labels && el.labels[0] && el.labels[0].innerText)
            || el.getAttribute('title') || el.getAttribute('placeholder') || el.innerText || el.getAttribute('alt') || el.name || '').slice(0, 90);
          const out = []; let len = 0, cut = false;
          const push = s => { if (!s) return; if (len > MAX) { cut = true; return; } out.push(s); len += s.length + 1; };
          const head = [];
          head.push('Page: ' + document.title + ' — ' + location.href);
          const se = document.scrollingElement;
          if (se && se.scrollHeight > innerHeight + 4)
            head.push('Visible from ' + Math.round(scrollY / se.scrollHeight * 100) + '% to ' + Math.round(Math.min(1, (scrollY + innerHeight) / se.scrollHeight) * 100) + '% (the text below is for the whole page).');
          if (FIND) {
            const text = (root.innerText || '').toLowerCase(), f = FIND.toLowerCase();
            let n = 0, i = -1; while ((i = text.indexOf(f, i + 1)) >= 0) n++;
            head.push(n ? '«' + FIND + '» appears ' + n + (n === 1 ? ' time' : ' times') + ' in the visible part.' : '«' + FIND + '» does NOT appear in the visible part.');
          }
          const walk = node => {
            for (const n of node.childNodes) {
              if (cut) return;
              if (n.nodeType === 3) { const t = clean(n.textContent); if (t) push(t); continue; }
              if (n.nodeType !== 1) continue;
              const el = n, tag = el.tagName.toUpperCase();
              if (['SCRIPT', 'STYLE', 'NOSCRIPT', 'TEMPLATE', 'SVG', 'PATH', 'META', 'LINK'].includes(tag) || !vis(el)) continue;
              const role = el.getAttribute('role');
              if (/^H[1-6]$/.test(tag) || role === 'heading') { push('#'.repeat(/^H[1-6]$/.test(tag) ? +tag[1] : (+el.getAttribute('aria-level') || 2)) + ' ' + label(el)); continue; }
              if (tag === 'BUTTON' || role === 'button' || (tag === 'INPUT' && ['button', 'submit', 'reset'].includes(el.type))) {
                push('[button] ' + (label(el) || el.value || '(no text)') + (el.disabled || el.getAttribute('aria-disabled') === 'true' ? ' (disabled)' : '')); continue; }
              if (tag === 'A' && el.hasAttribute('href') || role === 'link') { push('[link] ' + (label(el) || '(no text)') + ' → ' + (el.getAttribute('href') || '')); continue; }
              if (tag === 'INPUT' && ['checkbox', 'radio'].includes(el.type) || role === 'checkbox' || role === 'switch') {
                push('[' + (el.type === 'radio' ? 'option' : 'checkbox') + '] ' + label(el) + ' ' + (el.checked || el.getAttribute('aria-checked') === 'true' ? '✓' : '✗')); continue; }
              if (tag === 'INPUT' || tag === 'TEXTAREA' || role === 'textbox') {
                const v = el.type === 'password' ? (el.value ? '••••' : '') : clean(el.value || el.innerText).slice(0, 120);
                push('[field] ' + label(el) + ' = "' + v + '"' + (el.disabled ? ' (disabled)' : '') + (el.required ? ' (required)' : '')
                  + (el.validationMessage ? ' ⚠ ' + el.validationMessage : '')); continue; }
              if (tag === 'SELECT') { push('[list] ' + label(el) + ' = "' + clean(el.selectedOptions[0] && el.selectedOptions[0].text) + '"'); continue; }
              if (tag === 'IMG') { push('[image] ' + (el.alt || '(no alt)')); continue; }
              if (tag === 'DIALOG' || role === 'dialog' || role === 'alertdialog') push('[dialog]');
              if (role === 'alert' || role === 'status') push('[notice] ' + clean(el.innerText).slice(0, 200));
              else walk(el);
              if (el.shadowRoot) walk(el.shadowRoot);
            }
          };
          walk(root);
          return head.join('\n') + '\n\n' + out.join('\n') + (cut ? '\n… (cut: use a selector or a larger max_chars)' : '');
        })()
        """;

    /// <summary>
    /// Screenshot of what's visible. <paramref name="detail"/>: «baja» (640 px wide, JPEG), «normal» (1024 px, JPEG; the usual)
    /// or «alta» (1600 px, PNG, for fine details). An image costs tokens by its size (width × height / 750):
    /// at 1024 px, about 870; full screen, about 1500. Full page: up to 6000 px tall (at the same scale).
    /// </summary>
    public async Task<(byte[] Bytes, string Mime)> CaptureAsync(bool fullPage, string? detail = null, string? selector = null)
    {
        EnsureVisible();
        await Task.Delay(150);
        var core = Web.CoreWebView2;
        var (maxWidth, format, quality) = (detail ?? "normal").ToLowerInvariant() switch
        {
            "baja" or "low" => (640, "jpeg", 60),
            "alta" or "high" => (1600, "png", 100),
            _ => (800, "jpeg", 72),
        };
        var metrics = await core.CallDevToolsProtocolMethodAsync("Page.getLayoutMetrics", "{}");
        using var m = JsonDocument.Parse(metrics);
        var view = m.RootElement.GetProperty("cssVisualViewport");
        double vx = view.GetProperty("pageX").GetDouble(), vy = view.GetProperty("pageY").GetDouble();
        double vw = view.GetProperty("clientWidth").GetDouble(), vh = view.GetProperty("clientHeight").GetDouble();
        double x = vx, y = vy, w = vw, h = vh;
        if (selector is not null)
        {
            // Only that part of the page (in page coordinates, even if outside what's visible).
            var js = "(() => { const el = document.querySelector(" + JsonSerializer.Serialize(selector) + "); if (!el) return null; " +
                     "el.scrollIntoView({block:'nearest'}); const r = el.getBoundingClientRect(); " +
                     "return [r.left + scrollX, r.top + scrollY, r.width, r.height]; })()";
            var raw = await core.ExecuteScriptAsync(js);
            if (raw is "null" or "") throw new ArgumentException($"There's no element matching «{selector}».");
            var r = JsonSerializer.Deserialize<double[]>(raw)!;
            if (r[2] < 1 || r[3] < 1) throw new ArgumentException($"«{selector}» exists but isn't visible (0 size).");
            (x, y, w, h) = (r[0], r[1], r[2], Math.Min(6000, r[3]));
            fullPage = true; // it may go beyond what's visible
        }
        else if (fullPage)
        {
            var size = m.RootElement.GetProperty("cssContentSize");
            x = 0; y = 0;
            w = size.GetProperty("width").GetDouble();
            h = Math.Min(6000, size.GetProperty("height").GetDouble());
        }
        // The capture comes in physical pixels (screen at 150%, iPhone at 3×): it's converted to CSS size and, if wider, scaled down.
        double dpr = double.TryParse(await core.ExecuteScriptAsync("window.devicePixelRatio"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 1;
        double scale = Math.Min(1, maxWidth / Math.Max(1, w)) / dpr;
        var shot = await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", JsonSerializer.Serialize(new
        {
            format, quality = format == "png" ? (int?)null : quality, captureBeyondViewport = fullPage,
            clip = new { x, y, width = w, height = h, scale },
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        using var s = JsonDocument.Parse(shot);
        var bytes = Convert.FromBase64String(s.RootElement.GetProperty("data").GetString()!);
        // The panel zoom («shrunk to fit») changes the real scale: if it still comes out wider, it's scaled down here.
        return (Shrink(bytes, maxWidth, format, quality), format == "png" ? "image/png" : "image/jpeg");
    }

    private static byte[] Shrink(byte[] image, int maxWidth, string format, int quality)
    {
        try
        {
            using var input = new MemoryStream(image);
            var frame = System.Windows.Media.Imaging.BitmapFrame.Create(input, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            if (frame.PixelWidth <= maxWidth * 1.02) return image;
            double k = (double)maxWidth / frame.PixelWidth;
            var scaled = new System.Windows.Media.Imaging.TransformedBitmap(frame, new System.Windows.Media.ScaleTransform(k, k));
            System.Windows.Media.Imaging.BitmapEncoder enc = format == "png"
                ? new System.Windows.Media.Imaging.PngBitmapEncoder()
                : new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = quality };
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(scaled));
            using var output = new MemoryStream();
            enc.Save(output);
            return output.ToArray();
        }
        catch (Exception) { return image; } // if it can't be scaled down, the original
    }

    /// <summary>If the browser isn't visible (you're in the code), it's shown: only then is it painted and capturable.</summary>
    private void EnsureVisible()
    {
        if (!IsVisible) _workspace.OpenBrowser();
    }

    /// <summary>Runs JavaScript in the page and returns the result as JSON.</summary>
    public async Task<string> EvalAsync(string script)
    {
        var result = await Web.CoreWebView2.ExecuteScriptAsync(script);
        // A «document.body.innerHTML» can weigh hundreds of KB: it's trimmed so it doesn't fill the AI's context.
        return result.Length > 4000 ? result[..4000] + Loc.F("\n…(cut: {0} characters in total; ask for something more specific)", result.Length) : result;
    }

    /// <summary>desktop | ipad | iphone (like «Device»), and whether landscape. The buttons on top are set the same.</summary>
    public async Task SetDeviceAsync(string device, bool landscape)
    {
        var target = device.ToLowerInvariant() switch
        {
            "ipad" or "tablet" => "tablet", "iphone" or "movil" or "móvil" or "phone" => "phone",
            "monitor" => "monitor", "ajustada" or "panel" => "desktop",
            "pantalla" or "tu pantalla" or "screen" => "screen",
            "portatil" or "portátil" or "laptop" => "laptop",
            _ => "monitor", // «escritorio» or anything not understood: an office screen (1920 × 1080)
        };
        _syncingUi = true; // so the buttons' change notifications don't reload on their own
        try
        {
            foreach (var rb in LogicalChildrenOf<System.Windows.Controls.RadioButton>(this))
                if (rb.GroupName == "size" && rb.Tag is string tag) rb.IsChecked = tag == target;
            ModeDevice.IsChecked = target != "desktop";
            ModeWidth.IsChecked = target == "desktop";
        }
        finally { _syncingUi = false; }
        _device = DeviceFor(target);
        _emulate = _device is not null;
        _landscape = landscape && _device is not null;
        await ApplyDeviceAsync(reload: false);
        if (HasPage) await ReloadAndWaitAsync();
    }

    private static IEnumerable<T> LogicalChildrenOf<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T t) yield return t;
            foreach (var deeper in LogicalChildrenOf<T>(child)) yield return deeper;
        }
    }
}

/// <summary>
/// BooSight's open browsers (one per project window), so the MCP server finds the one for the project
/// the AI is asking about (or the last one used).
/// </summary>
public static class BooBrowsers
{
    private static readonly List<WeakReference<BrowserView>> Views = [];
    private static WeakReference<BrowserView>? _last;

    public static void Register(BrowserView view)
    {
        lock (Views) Views.Add(new WeakReference<BrowserView>(view));
    }

    public static void Unregister(BrowserView view)
    {
        lock (Views) Views.RemoveAll(w => !w.TryGetTarget(out var v) || v == view);
    }

    public static void MarkUsed(BrowserView view) => _last = new WeakReference<BrowserView>(view);

    /// <summary>That project window's browser (by its exact folder), or null.</summary>
    public static BrowserView? ForRoot(string root)
    {
        // The AI is going to use it: if it was paused because it wasn't visible, wake it up.
        var found = ForRootCore(root);
        found?.Wake();
        return found;
    }

    private static BrowserView? ForRootCore(string root)
    {
        lock (Views)
            return Views.Select(w => w.TryGetTarget(out var v) ? v : null).OfType<BrowserView>()
                .FirstOrDefault(v => string.Equals(Path.GetFullPath(v.Root).TrimEnd('\\'), Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The project's one (by folder name or path); if not given or not found, the last used.</summary>
    public static BrowserView? Find(string? project)
    {
        var found = FindCore(project);
        found?.Wake();
        return found;
    }

    private static BrowserView? FindCore(string? project)
    {
        List<BrowserView> all;
        lock (Views) all = Views.Select(w => w.TryGetTarget(out var v) ? v : null).OfType<BrowserView>().ToList();
        if (!string.IsNullOrWhiteSpace(project))
        {
            var match = all.FirstOrDefault(v => string.Equals(new DirectoryInfo(v.Root).Name, project.Trim(), StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(Path.GetFullPath(v.Root).TrimEnd('\\'), project.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
            // A name that isn't any open window's: better nothing than using another project's browser (and sessions).
            if (all.Count > 1) return null;
        }
        if (_last?.TryGetTarget(out var last) == true && all.Contains(last)) return last;
        return all.Count == 1 ? all[0] : all.FirstOrDefault(v => v.HasPage);
    }
}
