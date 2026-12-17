using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>Something that can be opened in the browser: a running server or a project .html page.</summary>
public sealed record BrowserSuggestion(string Url, string Title, string Detail);

/// <summary>
/// Browser inside BooSight (in the editor area, like the Tools): to see the application while the AI
/// works and test it right there. It reloads by itself when a project web file changes (whether the AI edits it or
/// you save it) and can be viewed at tablet or phone size.
/// </summary>
public partial class BrowserView : UserControl
{
    private WorkspaceViewModel _vm = null!;
    private WorkspaceWindow _workspace = null!;
    private bool _webReady;
    private FileSystemWatcher? _watcher;
    private readonly DispatcherTimer _reloadSoon = new() { Interval = TimeSpan.FromMilliseconds(800) };

    // Whatever, when it changes, changes what's shown on the page.
    private static readonly HashSet<string> WebFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".css", ".scss", ".sass", ".less", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx", ".vue", ".svelte",
        ".astro", ".razor", ".cshtml", ".json", ".svg", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".ico",
    };

    public BrowserView()
    {
        InitializeComponent();
        _reloadSoon.Tick += (_, _) =>
        {
            _reloadSoon.Stop();
            if (AutoReload.IsChecked == true && _webReady && Web.Source is { } src && IsLocal(src)) _ = ReloadWithChangesAsync();
        };
        InitChanges();
        // The device frame adapts to the available height.
        Loaded += async (_, _) => await ApplyDeviceAsync(reload: false); // the laptop frame from the start
        Stage.SizeChanged += async (_, _) => { if (_device is not null && (_emulate || _device.Desktop)) await ApplyDeviceAsync(reload: false); };
        Screen.SizeChanged += (_, _) => UpdateScreenClip();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F5 && _webReady) { TryReloadPage(); e.Handled = true; }
        };
    }

    public void Attach(WorkspaceViewModel vm, WorkspaceWindow workspace)
    {
        _vm = vm;
        _workspace = workspace;
        BooBrowsers.Register(this);
        vm.BackgroundItems.CollectionChanged += (_, _) =>
        {
            NoServers.Visibility = vm.BackgroundItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (Start.Visibility == Visibility.Visible) _ = ProbeServicesAsync();
        };
        // The last chosen view (by default, Monitor 1920 × 1080: the closest to an office screen).
        var (saved, emulate) = vm.BrowserView;
        _syncingUi = true;
        try
        {
            foreach (var rb in LogicalChildrenOf<RadioButton>(this))
                if (rb.GroupName == "size" && rb.Tag is string tag) rb.IsChecked = tag == saved;
            ModeDevice.IsChecked = emulate;
            ModeWidth.IsChecked = !emulate;
        }
        finally { _syncingUi = false; }
        _device = DeviceFor(saved);
        _emulate = emulate;
    }

    /// <summary>When shown: suggestions up to date, browser ready and watching files.</summary>
    public async Task ShownAsync()
    {
        BooBrowsers.MarkUsed(this);
        Wake();
        RefreshSuggestions();
        StartWatching();
        // The browser starts when the first page opens: hidden it never finishes starting.
        await Task.CompletedTask;
        bool quiet = QuietOpen;
        QuietOpen = false;
        if (!quiet && Web.Visibility != Visibility.Visible) Dispatcher.BeginInvoke(() => Address.Focus(), DispatcherPriority.Input);
    }

    /// <summary>Next time it's shown, without taking keyboard focus (BooSight opened it, not you).</summary>
    public bool QuietOpen { get; set; }

    /// <summary>
    /// The window is closing: the browser is released here, on the UI thread. If left to the collector,
    /// WebView2's finaliser (GraphicsItemD3DImage) touches an already released object and closes all of BooSight without warning:
    /// it happened when opening and closing projects or the chat several times.
    /// </summary>
    public void Shutdown()
    {
        Hidden();
        _reloadSoon.Stop();
        _badgeTimer.Stop();
        _logTimer.Stop();
        _restTimer?.Stop();
        _webReady = false;
        try { Web.Dispose(); }
        catch (Exception ex) { Services.BooLog.Error("liberar el navegador", ex); }
    }

    /// <summary>When hidden it stops watching (the page stays where it was).</summary>
    public void Hidden()
    {
        Rest(); // not visible: low memory and, after a while, paused
        _reloadGeneration++;
        _reloadSoon.Stop();
        _pendingCompare = false;
        _beforeReload = null;
        _watcher?.Dispose();
        _watcher = null;
    }

    private async Task EnsureWebAsync()
    {
        if (_webReady) return;
        try
        {
            Web = await Services.WebViews.InitAsync(Web, () => new Microsoft.Web.WebView2.Wpf.WebView2CompositionControl());
            _webReady = true;
            Web.CoreWebView2.Settings.IsGeneralAutofillEnabled = false;
            Web.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            await HookAgentAsync(); // console and end of each load, for the AI's tools
            var core = Web.CoreWebView2;
            core.SourceChanged += (_, _) => { if (!Address.IsKeyboardFocused) Address.Text = Pretty(Web.Source); };
            core.NavigationCompleted += (_, _) => _ = TintStatusBarAsync();
            // After reloading due to a change: to the same spot with what's new marked.
            core.NavigationCompleted += (_, e) => { if (e.IsSuccess) _ = CompareAfterReloadAsync(); else _pendingCompare = false; };
            core.HistoryChanged += (_, _) => { BackButton.IsEnabled = core.CanGoBack; ForwardButton.IsEnabled = core.CanGoForward; };
            // Links that open a new window: right here.
            core.NewWindowRequested += (_, e) => { e.Handled = true; core.Navigate(e.Uri); };
            // The development certificate (dotnet dev-certs, vite --https…) on localhost: accepted, only there.
            core.ServerCertificateErrorDetected += (_, e) =>
            {
                if (Uri.TryCreate(e.RequestUri, UriKind.Absolute, out var u) && IsLocal(u))
                    e.Action = Microsoft.Web.WebView2.Core.CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            };
            if (_device is not null) await ApplyDeviceAsync(reload: false); // the size was chosen before opening the page
        }
        catch (Exception ex)
        {
            Services.BooLog.Error("open the built-in browser", ex);
            Services.Troubles.Report(Services.Doctor.WebView2(ex, async () => { await EnsureWebAsync(); return _webReady; }));
        }
    }

    /// <summary>Ctrl+L: type an address (as in any browser).</summary>
    public void FocusAddress()
    {
        Dispatcher.BeginInvoke(() => { Address.Focus(); Address.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    // ───── Go to an address ─────

    public async void Navigate(string input)
    {
        input = input.Trim();
        if (input.Length == 0) return;
        var url = await WithRightSchemeAsync(ToUrl(input));
        Start.Visibility = Visibility.Collapsed;
        Web.Visibility = Visibility.Visible; // before starting it: the composition control needs to be in view
        await EnsureWebAsync();
        if (!_webReady) { Start.Visibility = Visibility.Visible; Web.Visibility = Visibility.Collapsed; return; }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            Services.Troubles.Report(new Services.Trouble("address", Loc.F("“{0}” isn't a valid address.", input)));
            return;
        }
        if (uri.IsFile) { uri = ServeLocal(uri); url = uri.AbsoluteUri; }
        Address.Text = Pretty(uri);
        try { Web.CoreWebView2.Navigate(url); }
        catch (ArgumentException) { Services.Troubles.Report(new Services.Trouble("address", Loc.F("“{0}” isn't a valid address.", input))); }
    }

    /// <summary>localhost:5173 → http://…; a path (project or full) → file:///…; with a dot → https://…; otherwise, search.</summary>
    private string ToUrl(string input)
    {
        if (input.Contains("://") || input.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return input;
        try
        {
            // «web\index.html?lang=en»: the file is what comes before the «?» or the «#»
            // (unless the path has a real «#», like a «C#» folder).
            var whole = Path.IsPathRooted(input) ? input : Path.Combine(_vm.Root, input);
            if (File.Exists(whole)) return new Uri(Path.GetFullPath(whole)).AbsoluteUri;
            var cut = input.IndexOfAny(['?', '#']);
            var path = cut < 0 ? input : input[..cut];
            var file = Path.IsPathRooted(path) ? path : Path.Combine(_vm.Root, path);
            if (File.Exists(file)) return new Uri(Path.GetFullPath(file)).AbsoluteUri + (cut < 0 ? "" : input[cut..]);
        }
        catch (ArgumentException) { }
        if (input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || input.StartsWith("127.0.0.1") || input.StartsWith(":"))
            return "http://" + (input.StartsWith(":") ? "localhost" + input : input);
        if (!input.Contains(' ') && input.Contains('.')) return "https://" + input;
        return "https://duckduckgo.com/?q=" + Uri.EscapeDataString(input);
    }

    /// <summary>
    /// http://localhost:7217 to a server that only speaks HTTPS (normal in ASP.NET) cuts off without answering
    /// («didn't send any data»): the port is probed and, if it speaks TLS, https:// is used.
    /// </summary>
    private static async Task<string> WithRightSchemeAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "http" || !IsLocal(u)) return url;
        return await SpeaksTlsAsync(u.Port) ? "https" + url[4..] : url;
    }

    private static async Task<bool> SpeaksTlsAsync(int port)
    {
        try
        {
            using var cts = new CancellationTokenSource(1500);
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync("localhost", port, cts.Token);
            using var ssl = new System.Net.Security.SslStream(tcp.GetStream(), false);
            await ssl.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                RemoteCertificateValidationCallback = (_, _, _, _) => true, // only to know whether it speaks TLS
            }, cts.Token);
            return true;
        }
        catch { return false; }
    }

    private static bool IsLocal(Uri u) => u.IsFile || u.Host is "localhost" or "127.0.0.1" or "[::1]" || Served.ContainsKey(u.Host);

    // ───── Pages on disk, served as a website ─────
    // With file:/// the browser blocks fetch(), JS modules and fonts from the same folder: many static websites
    // show half-broken. So the folder (the project's, if the file is inside) is served at https://<name>.boosight/,
    // only inside this browser and with no real server: WebView2 does it by reading the files.

    private const string ServedSuffix = ".boosight";
    /// <summary>Host → folder, for all of BooSight's browsers.</summary>
    private static readonly Dictionary<string, string> Served = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _mapped = new(StringComparer.OrdinalIgnoreCase);

    private Uri ServeLocal(Uri file)
    {
        try
        {
            var path = Path.GetFullPath(file.LocalPath);
            // Only project (or workspace) folders: a loose .html in Downloads doesn't expose that whole folder.
            var folder = _vm.AllRoots.Select(r => Path.GetFullPath(r).TrimEnd('\\'))
                .Where(r => path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.Length).FirstOrDefault();
            if (folder is null) return file; // outside the project: as before, file:///
            var name = new string(Path.GetFileName(folder).ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).Take(24).ToArray());
            // Always the same name for the same folder (GetHashCode changes on every startup): that way the page's
            // localStorage and cookies are kept, and an old address still works.
            uint hash = 2166136261;
            foreach (var c in folder.ToLowerInvariant()) hash = (hash ^ c) * 16777619;
            var host = $"{(name.Length > 0 ? name : "local")}-{hash % 100000:00000}{ServedSuffix}";
            lock (Served) Served[host] = folder;
            if (_mapped.Add(host))
                // Deny: the page only reads from its own site. Another website open here can't request its .env or its .git.
                Web.CoreWebView2.SetVirtualHostNameToFolderMapping(host, folder,
                    Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Deny);
            var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
            var escaped = string.Join('/', relative.Split('/').Select(Uri.EscapeDataString));
            return new Uri($"https://{host}/{escaped}{file.Query}{file.Fragment}");
        }
        catch (Exception ex)
        {
            Services.BooLog.Error("servir " + file.LocalPath, ex);
            return file; // as before: file:///
        }
    }

    /// <summary>The disk path of a served page (for the bar and to open it outside), or null.</summary>
    private static string? LocalPathOf(Uri u)
    {
        string? folder;
        lock (Served) if (!Served.TryGetValue(u.Host, out folder)) return null;
        return Path.Combine(folder, Uri.UnescapeDataString(u.AbsolutePath.TrimStart('/')).Replace('/', '\\')) + u.Query + u.Fragment;
    }

    /// <summary>What the bar shows: no «http://» in front for local ones; files, with their path.</summary>
    private static string Pretty(Uri? u) =>
        u is null ? "" : u.IsFile ? u.LocalPath : LocalPathOf(u) is { } local ? local
        : u.Host is "localhost" or "127.0.0.1" ? u.AbsoluteUri.Replace("http://", "") : u.AbsoluteUri;

    private void Address_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Navigate(Address.Text);
        e.Handled = true;
    }

    private void Address_GotFocus(object sender, KeyboardFocusChangedEventArgs e) => Dispatcher.BeginInvoke(Address.SelectAll, DispatcherPriority.Input);

    private void Back_Click(object sender, RoutedEventArgs e) { if (_webReady && Web.CanGoBack) Web.GoBack(); }
    private void Forward_Click(object sender, RoutedEventArgs e) { if (_webReady && Web.CanGoForward) Web.GoForward(); }

    private void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_webReady && Web.Visibility == Visibility.Visible) TryReloadPage();
        else RefreshSuggestions();
    }

    private void OpenOutside_Click(object sender, RoutedEventArgs e)
    {
        var target = _webReady && Web.Visibility == Visibility.Visible
            ? Web.Source is { } src && LocalPathOf(src) is { } local ? new Uri(local.Split('?', '#')[0]).AbsoluteUri : Web.Source?.AbsoluteUri
            : null;
        if (target is null) return;
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { /* sin navegador */ }
    }

    private void BackToFile_Click(object sender, RoutedEventArgs e) => _workspace.HideBrowser();

    // ───── Home: the panel (on top of the page, which stays loaded underneath) ─────

    private void Home_Click(object sender, RoutedEventArgs e) => ShowPanel();

    /// <summary>Shows the home panel. If there was a page, it stays underneath and you go back with «Back to …».</summary>
    /// <summary>Is the page shown (not the home panel)?</summary>
    public bool PanelHidden => Start.Visibility != Visibility.Visible;

    public void ShowPanel()
    {
        RefreshSuggestions();
        LogView.Visibility = Visibility.Collapsed; Start.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        PanelBody.Visibility = Visibility.Visible;
        _logTimer.Stop();
        BackToPage.Visibility = HasPage ? Visibility.Visible : Visibility.Collapsed;
        if (HasPage) BackToPage.Content = Loc.F("← Back to the page · {0}", Short(Web.Source!));
        Start.Visibility = Visibility.Visible;
        Start.ScrollToTop();
    }

    /// <summary>«localhost:7240/Account/Login» (without scheme or parameters, and short).</summary>
    private static string Short(Uri u)
    {
        var s = (u.IsFile ? Path.GetFileName(u.LocalPath) : LocalPathOf(u) is not null ? Path.GetFileName(u.AbsolutePath) : u.Authority + u.AbsolutePath).TrimEnd('/');
        return s.Length > 60 ? s[..57] + Loc.T("…") : s;
    }

    private void BackToPage_Click(object sender, RoutedEventArgs e)
    {
        _logTimer.Stop();
        Start.Visibility = Visibility.Collapsed;
    }

    private void AutoOpen_Click(object sender, RoutedEventArgs e)
    {
        var s = _vm.Settings.Current;
        s.BrowserAutoOpen = AutoOpenCheck.IsChecked == true;
        _vm.Settings.Save(s);
    }

    private static BackgroundRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as BackgroundRow;

    private void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string hostPort) Navigate("http://" + hostPort);
    }

    private void Swagger_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender)?.SwaggerUrl is { } url) Navigate(url);
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) _vm.StopBackgroundItemCommand.Execute(row);
    }

    // ───── What each service is: website (HTML) or API (Swagger) ─────

    private static readonly System.Net.Http.HttpClient Probe = new(new System.Net.Http.HttpClientHandler
    {
        // Only localhost is probed: its development certificate is fine.
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        AllowAutoRedirect = true,
    }) { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>Checks (once per row) whether each address serves a website or has Swagger.</summary>
    private async Task ProbeServicesAsync()
    {
        foreach (var row in _vm.BackgroundItems.Where(r => r.HasUrls && !_probed.Contains(r)).ToList())
        {
            _probed.Add(row);
            foreach (var hostPort in row.Urls)
            {
                var url = await WithRightSchemeAsync("http://" + hostPort);
                if (row.WebUrl is null && await IsHtmlAsync(url)) row.WebUrl = url;
                if (row.SwaggerUrl is null && await IsSwaggerAsync(url.TrimEnd('/') + "/swagger/index.html")) row.SwaggerUrl = url.TrimEnd('/') + "/swagger";
            }
        }
    }

    private readonly HashSet<BackgroundRow> _probed = [];

    /// <summary>A real Swagger UI page (a website returning its HTML for any path doesn't count).</summary>
    private static async Task<bool> IsSwaggerAsync(string url)
    {
        try
        {
            using var r = await Probe.GetAsync(url);
            return r.IsSuccessStatusCode && (await r.Content.ReadAsStringAsync()).Contains("swagger-ui", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static async Task<bool> IsHtmlAsync(string url)
    {
        try
        {
            using var r = await Probe.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
            return r.IsSuccessStatusCode && r.Content.Headers.ContentType?.MediaType == "text/html";
        }
        catch { return false; }
    }

    /// <summary>
    /// The AI started something: the project's website opens (the first project that has one, even if it was already running);
    /// if there are only APIs or workers, the services panel.
    /// </summary>
    public async Task OpenStartedAsync()
    {
        await Task.Delay(1500); // let it finish starting
        await _vm.RefreshBackgroundAsync();
        _probed.Clear();
        await ProbeServicesAsync();
        var order = _vm.AllRoots.ToList();
        var web = _vm.BackgroundItems.Where(r => r.WebUrl is not null)
            .OrderBy(r => r.ProjectRoot is { } pr ? order.FindIndex(o => string.Equals(o.TrimEnd('\\'), pr, StringComparison.OrdinalIgnoreCase)) : 99)
            .FirstOrDefault();
        if (web is not null) Navigate(web.WebUrl!);
        else ShowPanel();
    }

    // ───── A service's log ─────

    private readonly DispatcherTimer _logTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private string? _logFile;

    private async void Log_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        _logLength = -1; // even if it's the same log as before: reread it in full
        PanelBody.Visibility = Visibility.Collapsed;
        LogView.Visibility = Visibility.Visible;
        // The log has its own scroll (and scrolls by itself): the panel mustn't give it infinite height.
        Start.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        LogTitle.Text = Loc.F("Log of {0}", row.Title);
        LogPath.Text = Loc.T("Looking for its log file…");
        LogText.Text = "";
        LogOpenFile.Visibility = Visibility.Collapsed;
        var root = row.ProjectRoot ?? _vm.Root;
        _logFile = await Task.Run(() => FindLog(root, row));
        if (_logFile is null)
        {
            LogPath.Text = "";
            LogText.Text = Loc.T("This service doesn't write its output to any .log file in the project (it usually only prints it to the console).\n\n") +
                           (row.ByAgent
                               ? Loc.T("The AI started it: ask it in the chat “show me the output of ") + row.Name + Loc.T("”, or to start it saving the output to a file.")
                               : Loc.T("Check the console or Visual Studio where you started it.")) +
                           Loc.T("\n\nIf the project uses Serilog or NLog with a file (e.g. Logs/app-.log), it'll show up here as soon as it writes something.");
            return;
        }
        LogPath.Text = _logFile;
        LogOpenFile.Visibility = Visibility.Visible;
        _logTimer.Tick -= LogTick;
        _logTimer.Tick += LogTick;
        _logTimer.Start();
        LogTick(null, EventArgs.Empty);
    }

    private long _logLength = -1;

    private void LogTick(object? sender, EventArgs e)
    {
        if (_logFile is null || LogView.Visibility != Visibility.Visible || Start.Visibility != Visibility.Visible) { _logTimer.Stop(); return; }
        try
        {
            var info = new FileInfo(_logFile);
            if (info.Length == _logLength) return;
            _logLength = info.Length;
            using var fs = new FileStream(_logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int Tail = 96 * 1024;
            if (fs.Length > Tail) fs.Seek(-Tail, SeekOrigin.End);
            using var reader = new StreamReader(fs);
            var lines = reader.ReadToEnd().Split('\n');
            bool atEnd = LogText.VerticalOffset + LogText.ViewportHeight >= LogText.ExtentHeight - 4 || LogText.Text.Length == 0;
            LogText.Text = string.Join('\n', lines.Skip(fs.Length > Tail ? 1 : 0).TakeLast(400)).TrimEnd();
            if (atEnd) Dispatcher.BeginInvoke(LogText.ScrollToEnd, DispatcherPriority.Loaded); // after measuring the new text
        }
        catch (IOException) { }
    }

    private void LogBack_Click(object sender, RoutedEventArgs e)
    {
        _logTimer.Stop();
        _logLength = -1;
        LogView.Visibility = Visibility.Collapsed; Start.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        PanelBody.Visibility = Visibility.Visible;
    }

    private void LogOpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (_logFile is not null) _workspace.OpenFileAt(_logFile, int.MaxValue);
    }

    /// <summary>
    /// The .log a service is writing: the project's most recent one (bin included, where they usually write when
    /// running), preferably if its path contains the service's name. No node_modules, .git or obj.
    /// </summary>
    private static string? FindLog(string root, BackgroundRow row)
    {
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "obj", ".vs", "packages", ".angular", ".next", "dist" };
        var found = new List<FileInfo>();
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));
        int dirs = 0;
        while (stack.Count > 0 && dirs++ < 4000)
        {
            var (dir, depth) = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.log")) found.Add(new FileInfo(f));
                if (Path.GetFileName(dir).Equals("logs", StringComparison.OrdinalIgnoreCase))
                    foreach (var f in Directory.EnumerateFiles(dir, "*.txt")) found.Add(new FileInfo(f));
                if (depth < 9)
                    foreach (var d in Directory.EnumerateDirectories(dir))
                        if (!skip.Contains(Path.GetFileName(d))) stack.Push((d, depth + 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var service = Path.GetFileNameWithoutExtension(row.ExeName);
        var since = row.Started.AddMinutes(-5);
        return found
            .Where(f => f.LastWriteTime >= since)
            .OrderByDescending(f => f.FullName.Contains(service, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => f.LastWriteTime)
            .FirstOrDefault()?.FullName;
    }

    private void Suggestion_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string url) Navigate(url);
    }

    // ───── Desktop / iPad / iPhone, and «Width only» or «Device» ─────

    /// <summary>
    /// A device: screen in CSS px, density, how the browser presents itself, and its frame: outer and
    /// screen radius, bezel thickness, status bar and home indicator height, and whether it has a Dynamic Island.
    /// </summary>
    private sealed record Device(string Name, int Width, int Height, double Dpr, string UserAgent,
        double OuterRadius, double ScreenRadius, double Border, double Status, double Home, bool Island, bool Desktop = false);

    private static readonly Device Tablet = new(Loc.T("iPad Air"), 820, 1180, 2,
        Loc.T("Mozilla/5.0 (iPad; CPU OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1"),
        OuterRadius: 34, ScreenRadius: 20, Border: 14, Status: 24, Home: 20, Island: false);
    private static readonly Device Phone = new("iPhone 15", 393, 852, 3,
        Loc.T("Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1"),
        OuterRadius: 62, ScreenRadius: 52, Border: 10, Status: 54, Home: 30, Island: true);

    // Computer screens: at their real size and shrunk to fit (no sideways scroll). Desktop browser, mouse.
    private static readonly Device Laptop = new(Loc.T("Laptop"), 1440, 900, 1, "",
        OuterRadius: 12, ScreenRadius: 4, Border: 10, Status: 0, Home: 0, Island: false, Desktop: true);
    private static readonly Device Monitor = new(Loc.T("Monitor"), 1920, 1080, 1, "",
        OuterRadius: 10, ScreenRadius: 2, Border: 12, Status: 0, Home: 0, Island: false, Desktop: true);

    /// <summary>
    /// Your screen: what the page measures in your browser with the window maximised (your monitor's width; height
    /// minus the taskbar and the browser's bars, about 130 px). That way it looks the same as outside BooSight.
    /// </summary>
    private static readonly Device MyScreen = new(Loc.T("Your screen"),
        (int)SystemParameters.PrimaryScreenWidth, Math.Max(600, (int)SystemParameters.WorkArea.Height - 130), 1, "",
        OuterRadius: 10, ScreenRadius: 2, Border: 12, Status: 0, Home: 0, Island: false, Desktop: true);

    private static Device? DeviceFor(string tag) => tag switch
    {
        "tablet" => Tablet, "phone" => Phone, "laptop" => Laptop, "monitor" => Monitor, "screen" => MyScreen, _ => null,
    };

    private Device? _device = Monitor; // null = panel width («Fitted»). The last chosen one is set at the start.
    private bool _emulate;            // «Device» (otherwise «Width only»)
    private bool _syncingUi;          // the AI is setting the buttons to the device it asked for
    private bool _landscape;
    private string? _desktopUserAgent;

    private async void Size_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || Frame is null || sender is not RadioButton { Tag: string tag }) return;
        _device = DeviceFor(tag);
        _vm.BrowserView = (tag, _emulate); // remembered for next time
        _landscape = false;
        await ApplyDeviceAsync(reload: true);
    }

    private async void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || Frame is null) return;
        _emulate = ModeDevice.IsChecked == true;
        _vm.BrowserView = (_vm.BrowserView.Device, _emulate);
        await ApplyDeviceAsync(reload: true);
    }

    private async void Rotate_Click(object sender, RoutedEventArgs e)
    {
        _landscape = !_landscape;
        await ApplyDeviceAsync(reload: false);
    }

    /// <summary>
    /// Desktop: full width. «Width only»: the page at that width, centred. «Device»: like an iPhone or iPad:
    /// thin frame, rounded screen with its status bar and home indicator, the whole device scaled to
    /// fit, and the page emulated with Chromium's tools (screen and density, iOS Safari, touch, orientation).
    /// </summary>
    private async Task ApplyDeviceAsync(bool reload)
    {
        // Laptop and Monitor always go at their real size; iPad and iPhone, «Width only» or «Device».
        bool device = _device is not null && (_emulate || _device.Desktop);
        bool mobile = _device is { Desktop: false };
        ModeBar.Visibility = mobile ? Visibility.Visible : Visibility.Collapsed;
        RotateButton.Visibility = device && mobile ? Visibility.Visible : Visibility.Collapsed;

        int w = 0, h = 0;
        if (_device is { } d) (w, h) = _landscape ? (d.Height, d.Width) : (d.Width, d.Height);
        int viewH = h;

        // By default, no device
        Bezel.LayoutTransform = Transform.Identity;
        Bezel.Padding = new Thickness(0);
        Bezel.CornerRadius = new CornerRadius(0);
        Bezel.Background = null;
        Bezel.BorderThickness = new Thickness(0);
        Bezel.HorizontalAlignment = HorizontalAlignment.Stretch;
        Bezel.VerticalAlignment = VerticalAlignment.Stretch;
        StatusBar.Visibility = HomeBar.Visibility = Visibility.Collapsed;
        Frame.Width = Frame.Height = double.NaN;
        Frame.BorderThickness = new Thickness(0);
        Screen.Clip = null;

        bool free = _device is null;
        GripRight.Visibility = GripBottom.Visibility = GripCorner.Visibility = free ? Visibility.Visible : Visibility.Collapsed;
        GripCol.Width = new GridLength(free ? 14 : 0);
        GripRow.Height = new GridLength(free ? 14 : 0);
        if (_device is null)
        {
            // «Fitted»: the whole panel or the size you gave it with the handles.
            if (_freeSize is { } fs)
            {
                Bezel.HorizontalAlignment = HorizontalAlignment.Left;
                Bezel.VerticalAlignment = VerticalAlignment.Top;
                Frame.Width = fs.Width;
                Frame.Height = fs.Height;
                Frame.BorderThickness = new Thickness(1);
            }
            DeviceLabel.Margin = new Thickness(0, 3, 0, 4);
            DeviceLabel.Text = _freeSize is { } size
                ? Loc.F("Fitted · {0:0} × {1:0} · drag the handles (double click: the whole panel)", size.Width, size.Height)
                : Loc.T("Fitted · the whole panel · drag the right or bottom handles to give it another size");
            DeviceLabel.Visibility = Visibility.Visible;
        }
        else if (!device)
        {
            Bezel.HorizontalAlignment = HorizontalAlignment.Center;
            Frame.Width = w;
            Frame.BorderThickness = new Thickness(1, 0, 1, 0);
            DeviceLabel.Text = Loc.F("{0} · {1} px wide (width only: mouse and desktop browser)", _device.Name, w);
            DeviceLabel.Visibility = Visibility.Visible;
        }
        else
        {
            var dev = _device!;
            // iPhone in landscape: no status bar (like iOS). The home indicator stays at the bottom.
            double status = _landscape && dev.Island ? 0 : dev.Status;
            double home = dev.Home;
            viewH = (int)(h - status - home);

            StatusBar.Height = status;
            StatusBar.Visibility = status > 0 ? Visibility.Visible : Visibility.Collapsed;
            Island.Visibility = dev.Island ? Visibility.Visible : Visibility.Collapsed;
            StatusTime.Margin = new Thickness(dev.Island ? 34 : 18, 0, 0, 0);
            HomeBar.Height = home;
            HomeBar.Visibility = home > 0 ? Visibility.Visible : Visibility.Collapsed;
            HomePill.Width = dev.Island ? 134 : 180;
            Frame.Width = w;
            Frame.Height = viewH;

            Bezel.HorizontalAlignment = HorizontalAlignment.Center;
            Bezel.VerticalAlignment = VerticalAlignment.Top;
            if (dev.Desktop)
            {
                // Computer screens: no frame, so all the room is used (just a thin line around).
                Bezel.Padding = new Thickness(0);
                Bezel.CornerRadius = new CornerRadius(0);
                Bezel.Background = null;
                Bezel.SetResourceReference(Border.BorderBrushProperty, "Line");
                Bezel.BorderThickness = new Thickness(1);
            }
            else
            {
                Bezel.Padding = new Thickness(dev.Border);
                Bezel.CornerRadius = new CornerRadius(dev.OuterRadius);
                Bezel.Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1C));
                Bezel.BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3E));
                Bezel.BorderThickness = new Thickness(1.5);
            }
            DeviceLabel.Margin = dev.Desktop ? new Thickness(0, 3, 0, 4) : new Thickness(0, 10, 0, 8);

            // The whole device scaled to fit (the page keeps its real size in CSS px).
            double frame = dev.Desktop ? 2 : dev.Border * 2 + 3;
            double totalW = w + frame, totalH = h + frame;
            double roomW = Math.Max(200, Stage.ActualWidth - (dev.Desktop ? 4 : 40)),
                   roomH = Math.Max(200, Stage.ActualHeight - (dev.Desktop ? 26 : 50));
            double scale = Math.Min(1, Math.Min(roomW / totalW, roomH / totalH));
            if (dev.Desktop)
            {
                // Computer screens: the frame at the shrunk size and the page with the browser's own zoom
                // (not a transform): that way its popups (autocomplete, <select> dropdowns) appear in the right place.
                Bezel.LayoutTransform = Transform.Identity;
                Frame.Width = Math.Ceiling(w * scale);
                _zoom = Frame.Width / w; // exact: the page is exactly w CSS px wide
                Frame.Height = Math.Ceiling(viewH * _zoom);
            }
            else
            {
                Bezel.LayoutTransform = scale < 1 ? new ScaleTransform(scale, scale) : Transform.Identity;
                _zoom = 1;
            }
            UpdateScreenClip();

            DeviceLabel.Text = dev.Desktop
                ? $"{dev.Name} · {w} × {h}" + (scale < 1 ? Loc.F(" · at {0:P0} so it all fits", scale) : "")
                : Loc.F("{0}{1} · {2} × {3} · {4:0}× · touch · iOS Safari", dev.Name, (_landscape ? Loc.T(" (landscape)") : ""), w, h, dev.Dpr) +
                               (scale < 1 ? $" · al {scale:P0}" : "");
            DeviceLabel.Visibility = Visibility.Visible;
        }

        if (!device) _zoom = 1;
        if (!_webReady) return;
        var core = Web.CoreWebView2;
        _desktopUserAgent ??= core.Settings.UserAgent;
        try
        {
            if (Math.Abs(Web.ZoomFactor - _zoom) > 0.001) Web.ZoomFactor = _zoom;
            if (device && !_device!.Desktop)
            {
                await core.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride", System.Text.Json.JsonSerializer.Serialize(new
                {
                    width = w, height = viewH, deviceScaleFactor = _device!.Dpr, mobile = true,
                    screenWidth = w, screenHeight = h,
                    screenOrientation = new { type = _landscape ? "landscapePrimary" : "portraitPrimary", angle = _landscape ? 90 : 0 },
                }));
                await core.CallDevToolsProtocolMethodAsync("Emulation.setTouchEmulationEnabled", """{"enabled":true,"maxTouchPoints":5}""");
                await core.CallDevToolsProtocolMethodAsync("Emulation.setEmitTouchEventsForMouse", """{"enabled":true,"configuration":"mobile"}""");
                core.Settings.UserAgent = _device.UserAgent;
            }
            else
            {
                await core.CallDevToolsProtocolMethodAsync("Emulation.clearDeviceMetricsOverride", "{}");
                await core.CallDevToolsProtocolMethodAsync("Emulation.setTouchEmulationEnabled", """{"enabled":false}""");
                await core.CallDevToolsProtocolMethodAsync("Emulation.setEmitTouchEventsForMouse", """{"enabled":false}""");
                core.Settings.UserAgent = _desktopUserAgent;
            }
        }
        catch (Exception ex) { Services.BooLog.Error("emular el dispositivo", ex); }
        // The website decides many things on load (browser, touch): reload so it looks like on the device.
        if (reload && Web.Visibility == Visibility.Visible) TryReloadPage();
        else _ = TintStatusBarAsync();
    }

    /// <summary>Rounded screen corners (only in «Device»).</summary>
    // ───── «Fitted» with handles ─────

    private Size? _freeSize; // null = the whole panel
    private double _zoom = 1; // browser zoom on computer screens (so they fit)

    private void Resize_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e) =>
        _freeSize ??= new Size(Frame.ActualWidth, Frame.ActualHeight);

    private void Resize_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (_freeSize is not { } s) return;
        double maxW = Math.Max(320, Stage.ActualWidth - 20), maxH = Math.Max(240, Stage.ActualHeight - 40);
        double w = sender == GripBottom ? s.Width : Math.Clamp(s.Width + e.HorizontalChange, 240, maxW);
        double h = sender == GripRight ? s.Height : Math.Clamp(s.Height + e.VerticalChange, 200, maxH);
        _freeSize = new Size(Math.Round(w), Math.Round(h));
        // Only the size and the label (fluid): the page adapts by itself to the frame's new size.
        Bezel.HorizontalAlignment = HorizontalAlignment.Left;
        Bezel.VerticalAlignment = VerticalAlignment.Top;
        Frame.Width = _freeSize.Value.Width;
        Frame.Height = _freeSize.Value.Height;
        Frame.BorderThickness = new Thickness(1);
        DeviceLabel.Text = Loc.F("Fitted · {0:0} × {1:0} · drag the handles (double click: the whole panel)", _freeSize.Value.Width, _freeSize.Value.Height);
    }

    private void Resize_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _freeSize = null;
        _ = ApplyDeviceAsync(reload: false);
    }

    private void UpdateScreenClip()
    {
        if (_device is not { } dev || dev.Desktop || !_emulate || Screen.ActualWidth <= 0) { Screen.Clip = null; return; }
        Screen.Clip = new RectangleGeometry(new Rect(0, 0, Screen.ActualWidth, Screen.ActualHeight), dev.ScreenRadius, dev.ScreenRadius);
    }

    /// <summary>
    /// Like iOS: the status bar and the bottom bar take the page's colour (theme-color or the top/bottom background),
    /// with the time and icons in black or white as needed.
    /// </summary>
    private async Task TintStatusBarAsync()
    {
        if (!_webReady || _device is null || !_emulate) return;
        const string js = """
            (() => {
              const bg = el => { while (el) { const c = getComputedStyle(el).backgroundColor;
                  if (c && c !== 'rgba(0, 0, 0, 0)' && c !== 'transparent') return c; el = el.parentElement; } return 'rgb(255, 255, 255)'; };
              const meta = document.querySelector('meta[name="theme-color"]');
              const top = meta && meta.content ? meta.content : bg(document.elementFromPoint(innerWidth / 2, 2) || document.body);
              const bottom = bg(document.elementFromPoint(innerWidth / 2, innerHeight - 2) || document.body);
              return JSON.stringify({ top, bottom });
            })()
            """;
        try
        {
            var raw = await Web.CoreWebView2.ExecuteScriptAsync(js);
            var json = System.Text.Json.JsonSerializer.Deserialize<string>(raw);
            if (json is null) return;
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var top = ParseCss(doc.RootElement.GetProperty("top").GetString()) ?? Colors.White;
            var bottom = ParseCss(doc.RootElement.GetProperty("bottom").GetString()) ?? Colors.White;
            StatusBar.Background = new SolidColorBrush(top);
            HomeBar.Background = new SolidColorBrush(bottom);
            var ink = new SolidColorBrush(IsDark(top) ? Colors.White : Colors.Black);
            StatusTime.Foreground = ink;
            foreach (var r in new[] { Sig1, Sig2, Sig3, Sig4 }) r.Fill = ink;
            Wifi.Fill = ink;
            Battery.BorderBrush = new SolidColorBrush(Color.FromArgb(0x88, ((SolidColorBrush)ink).Color.R, ((SolidColorBrush)ink).Color.G, ((SolidColorBrush)ink).Color.B));
            BatteryFill.Background = ink;
            HomePill.Background = new SolidColorBrush(IsDark(bottom) ? Colors.White : Colors.Black);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or ArgumentException) { }
    }

    private static bool IsDark(Color c) => 0.299 * c.R + 0.587 * c.G + 0.114 * c.B < 140;

    /// <summary>«rgb(1, 2, 3)», «rgba(…)», «#abc» or «#aabbcc» → colour (null if not understood).</summary>
    private static Color? ParseCss(string? css)
    {
        if (string.IsNullOrWhiteSpace(css)) return null;
        css = css.Trim();
        var m = System.Text.RegularExpressions.Regex.Match(css, @"rgba?\(\s*(\d+)[,\s]+(\d+)[,\s]+(\d+)");
        if (m.Success) return Color.FromRgb(byte.Parse(m.Groups[1].Value), byte.Parse(m.Groups[2].Value), byte.Parse(m.Groups[3].Value));
        try { return (Color)ColorConverter.ConvertFromString(css); } catch { return null; }
    }

    // ───── What can be opened ─────

    private void RefreshSuggestions()
    {
        ServiceList.ItemsSource = _vm.BackgroundItems;
        NoServers.Visibility = _vm.BackgroundItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AutoOpenCheck.IsChecked = _vm.Settings.Current.BrowserAutoOpen;
        _ = ProbeServicesAsync();

        _ = RefreshPagesAsync();
    }

    private int _pagesRequest;

    /// <summary>The project's .html pages, searched off the window thread (slow in big repos).</summary>
    private async Task RefreshPagesAsync()
    {
        var root = _vm.Root;
        int request = ++_pagesRequest;
        List<BrowserSuggestion> pages;
        try
        {
            pages = await Task.Run(() => ProjectFiles.Enumerate(root)
                .Where(f => Path.GetExtension(f) is ".html" or ".htm" && !CodeTodoScanner.InHiddenFolder(root, f))
                .Take(12)
                .Select(f => new BrowserSuggestion(f, Path.GetFileName(f), Path.GetRelativePath(root, f)))
                .ToList());
        }
        catch (Exception ex) { Services.BooLog.Error("find the project's pages", ex); pages = []; }
        if (request != _pagesRequest) return; // another request came in: the newest one wins
        Pages.ItemsSource = pages;
        NoPages.Visibility = pages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ───── Reload by itself ─────

    private void StartWatching()
    {
        if (_watcher is not null) return;
        try
        {
            _watcher = new FileSystemWatcher(_vm.Root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            FileSystemEventHandler changed = (_, e) => OnFileChanged(e.FullPath);
            _watcher.Changed += changed;
            _watcher.Created += changed;
            _watcher.Renamed += (_, e) => OnFileChanged(e.FullPath);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException) { _watcher = null; }
    }

    // Build and tool folders: what changes there isn't code anyone edits (and it's often where the
    // running application itself saves its state, like target\release\state.json).
    private static readonly string[] SkipDirs =
    [
        @"\bin\", @"\obj\", @"\node_modules\", @"\.git\", @"\.vs\", @"\dist\", @"\.next\",
        @"\target\", @"\.gradle\", @"\__pycache__\", @"\.venv\", @"\venv\", @"\.claude\",
    ];

    // Files that rewrite themselves over and over: the application you're testing writes them (its state, its
    // data), not the AI or you. Reloading for them would make the page flicker and mark «changes» endlessly.
    private readonly Dictionary<string, Queue<DateTime>> _writes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _noisy = new(StringComparer.OrdinalIgnoreCase);

    private bool IsNoisy(string path)
    {
        lock (_writes)
        {
            if (_noisy.Contains(path)) return true;
            // While the AI is working it isn't counted: it may edit the same file several times in a row.
            if (_vm.IsBusy) return false;
            if (!_writes.TryGetValue(path, out var times)) _writes[path] = times = new Queue<DateTime>();
            var now = DateTime.UtcNow;
            // A single save arrives as several notifications in a row: they count as one if less than 1 s apart.
            if (times.Count > 0 && (now - times.Last()).TotalSeconds < 1) return false;
            times.Enqueue(now);
            while (times.Count > 0 && (now - times.Peek()).TotalSeconds > 40) times.Dequeue();
            if (times.Count < 4) return false;
            _noisy.Add(path);
            Services.BooLog.Info($"Auto reload: not reloading for {path} (it rewrites itself; the running application writes it)");
            return true;
        }
    }

    private void OnFileChanged(string path)
    {
        if (!WebFiles.Contains(Path.GetExtension(path))) return;
        foreach (var skip in SkipDirs)
            if (path.Contains(skip, StringComparison.OrdinalIgnoreCase)) return;
        if (IsNoisy(path)) return;
        NoteChangedFile(path);
        // Several writes in a row (the AI saves several files): a single reload at the end.
        Dispatcher.BeginInvoke(() => { if (_watcher is null) return; _reloadSoon.Stop(); _reloadSoon.Start(); });
    }
}
