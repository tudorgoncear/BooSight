using System.Collections.Concurrent;
using Boo.Workspace.Completion;

namespace Boo.Workspace.Lsp;

/// <summary>
/// Language servers of an open project: one per server, started the first time it's needed,
/// and syncing of open documents (open, changes with a small delay, close).
/// If a server isn't installed or fails, the editor carries on with basic autocompletion.
/// </summary>
public sealed class LspManager(string root) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Task<LspClient?>> _clients = new();
    private readonly ConcurrentDictionary<string, DocState> _docs = new(StringComparer.OrdinalIgnoreCase);

    private sealed class DocState
    {
        public LspClient? Client;
        /// <summary>The companions (Tailwind, Angular) that also have the document.</summary>
        public List<LspClient> Extras = [];
        public IEnumerable<LspClient> All => Client is null ? Extras : Extras.Prepend(Client);
        public int Version = 1;
        public CancellationTokenSource? PendingChange;
        public CancellationTokenSource? Pull;

        public void RequestDiagnostics(string path)
        {
            Pull?.Cancel();
            Pull = new();
            foreach (var client in All) _ = client.PullDiagnosticsAsync(path, Pull.Token);
        }

        public void Cancel()
        {
            PendingChange?.Cancel();
            Pull?.Cancel();
        }
        public Func<string>? GetText;
        public LanguageInfo? Lang;
    }

    // ── Sleep: a language server (node, clangd…) uses 50–300 MB. If you haven't touched the editor for a while
    //    they're closed, and when you type again they're started again with the same open documents.
    public static readonly TimeSpan SleepAfter = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, (LanguageInfo Lang, Func<string> GetText)> _asleep = new(StringComparer.OrdinalIgnoreCase);
    private long _lastUse = Environment.TickCount64;
    private Task? _waking;

    private void Touch() => Interlocked.Exchange(ref _lastUse, Environment.TickCount64);

    /// <summary>Servers are running and nobody has used them for <see cref="SleepAfter"/>.</summary>
    public bool ShouldSleep => !_clients.IsEmpty && Environment.TickCount64 - Interlocked.Read(ref _lastUse) > SleepAfter.TotalMilliseconds;

    /// <summary>Closes the servers and remembers which documents they had open.</summary>
    public async Task SleepAsync()
    {
        foreach (var (path, st) in _docs)
            if (st.Lang is { } lang && st.GetText is { } get) _asleep[path] = (lang, get);
        foreach (var doc in _docs.Values) doc.Cancel();
        _docs.Clear();
        var clients = _clients.Values.ToList();
        _clients.Clear();
        foreach (var t in clients)
            if (t.IsCompletedSuccessfully && t.Result is { } c)
                try { await c.DisposeAsync(); } catch { }
        Services.Perf.Note(Loc.F("language servers asleep after {0:0} min without using the editor", SleepAfter.TotalMinutes));
    }

    /// <summary>Reopens in the servers the documents they had before sleeping (on the UI thread).</summary>
    private Task WakeAsync()
    {
        if (_asleep.IsEmpty) return Task.CompletedTask;
        if (_waking is { IsCompleted: false }) return _waking;
        return _waking = Run();

        async Task Run()
        {
            try
            {
                foreach (var path in _asleep.Keys.ToList())
                    if (_asleep.TryRemove(path, out var d)) await OpenAsync(path, d.Lang, d.GetText);
            }
            finally { _waking = null; }
        }
    }

    /// <summary>Raised if a server doesn't start (to notify once).</summary>
    public event Action<LanguageServer, string>? ServerFailed;

    /// <summary>Client ready for that language, or null if its server isn't installed or hasn't started.</summary>
    public Task<LspClient?> GetClientAsync(LanguageInfo lang)
    {
        Touch();
        if (!_asleep.IsEmpty) return WakeAsync().ContinueWith(_ => GetClientCoreAsync(lang), SynchronizationContext.Current is null ? TaskScheduler.Default : TaskScheduler.FromCurrentSynchronizationContext()).Unwrap();
        return GetClientCoreAsync(lang);
    }

    private Task<LspClient?> GetClientCoreAsync(LanguageInfo lang)
    {
        if (LanguageServers.For(lang.Id) is not { } server) return Task.FromResult<LspClient?>(null);
        // Restricted mode: a language server can run the project's code (build scripts, macros, MSBuild targets).
        if (!Services.ProjectTrust.IsTrusted(root)) return Task.FromResult<LspClient?>(null);
        // Already started and alive: no looking for the program again (that scans the PATH and the registry, and was called on every key).
        if (_clients.TryGetValue(server.Name, out var running) && running.IsCompletedSuccessfully && running.Result is { IsAlive: true })
            return running;
        if (LanguageServers.Locate(server) is not { } exe) return Task.FromResult<LspClient?>(null);

        var task = _clients.GetOrAdd(server.Name, _ => StartAsync(server, exe));
        // If it died (or failed to start), try again next time.
        if (task.IsCompleted && (task.Result is null || !task.Result.IsAlive))
        {
            _clients.TryRemove(server.Name, out _);
            task = _clients.GetOrAdd(server.Name, _ => StartAsync(server, exe));
        }
        return task;
    }

    private async Task<LspClient?> StartAsync(LanguageServer server, string exe)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var client = await LspClient.StartAsync(server.Name, exe, server.ArgsFor?.Invoke(root) ?? server.Args, root, cts.Token, server.InitOptions?.Invoke(root));
            client.DiagnosticsPublished += (path, list) =>
            {
                var bySource = _diagnostics.GetOrAdd(path, _ => new ConcurrentDictionary<string, IReadOnlyList<LspDiagnostic>>());
                if (list.Count == 0) bySource.TryRemove(server.Name, out _); else bySource[server.Name] = list;
                DiagnosticsChanged?.Invoke(path);
            };
            return client;
        }
        catch (Exception ex)
        {
            ServerFailed?.Invoke(server, ex.Message);
            return null;
        }
    }

    public bool IsInstalled(LanguageInfo lang) =>
        LanguageServers.For(lang.Id) is { } s && LanguageServers.Locate(s) is not null;

    /// <summary>Is there a companion installed for this language in this project (Tailwind, Angular).</summary>
    public bool HasCompanions(LanguageInfo lang) => LanguageServers.Companions(lang.Id, root).Any(s => LanguageServers.Locate(s) is not null);

    private async Task<List<LspClient>> CompanionsAsync(LanguageInfo lang)
    {
        var list = new List<LspClient>();
        if (!Services.ProjectTrust.IsTrusted(root)) return list;
        foreach (var s in LanguageServers.Companions(lang.Id, root))
        {
            if (LanguageServers.Locate(s) is not { } exe) continue;
            var task = _clients.GetOrAdd(s.Name, _ => StartAsync(s, exe));
            if (task.IsCompleted && (task.Result is null || !task.Result.IsAlive))
            {
                _clients.TryRemove(s.Name, out _);
                task = _clients.GetOrAdd(s.Name, _ => StartAsync(s, exe));
            }
            if (await task is { IsAlive: true } c) list.Add(c);
        }
        return list;
    }

    /// <summary>The companions that have that document open (to add their suggestions).</summary>
    public IReadOnlyList<LspClient> CompanionClients(string path) => _docs.TryGetValue(path, out var st) ? st.Extras : [];

    /// <summary>Tells the server a document was opened. <paramref name="getText"/> is called on the UI thread.</summary>
    public async Task OpenAsync(string path, LanguageInfo lang, Func<string> getText)
    {
        Touch();
        _asleep.TryRemove(path, out _);
        var state = new DocState { GetText = getText, Lang = lang };
        if (!_docs.TryAdd(path, state)) return;
        var client = await GetClientCoreAsync(lang);
        var extras = await CompanionsAsync(lang);
        if (!_docs.TryGetValue(path, out var current) || current != state) return;
        if (client is null && extras.Count == 0) { _docs.TryRemove(path, out _); return; }
        state.Client = client;
        state.Extras = extras;
        var text = getText();
        foreach (var c in state.All) await c.DidOpenAsync(path, lang.Id, state.Version, text);
        if (_docs.GetValueOrDefault(path) == state) state.RequestDiagnostics(path);
    }

    /// <summary>The document changed: the full text is sent after 250 ms without typing.</summary>
    public void Changed(string path)
    {
        Touch();
        ClearBuildFile(path);
        if (_asleep.ContainsKey(path)) { _ = WakeAsync(); return; } // on waking, the current text is sent
        if (!_docs.TryGetValue(path, out var state)) return;
        state.Cancel();
        if (!state.All.Any()) return;
        var cts = state.PendingChange = new CancellationTokenSource();
        _ = SendAfterPauseAsync();

        async Task SendAfterPauseAsync()
        {
            try
            {
                await Task.Delay(250, cts.Token);
                if (state.PendingChange == cts) await FlushAsync(path);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Services.BooLog.Error("update LSP document", ex); }
        }
    }

    /// <summary>Before asking for suggestions: the server must have the text as it is right now.</summary>
    public async Task FlushAsync(string path)
    {
        Touch();
        if (_asleep.ContainsKey(path)) { await WakeAsync(); return; }
        if (!_docs.TryGetValue(path, out var state) || state.PendingChange is null) return;
        state.PendingChange.Cancel();
        state.PendingChange = null;
        state.Version++;
        var now = state.GetText!();
        foreach (var c in state.All) await c.DidChangeAsync(path, state.Version, now);
        if (_docs.GetValueOrDefault(path) == state && state.PendingChange is null) state.RequestDiagnostics(path);
    }

    private readonly Dictionary<string, CancellationTokenSource> _syntax = new(StringComparer.OrdinalIgnoreCase);
    private const string SyntaxSource = "BooSight.Syntax";

    // AvalonEdit's text is read on the UI thread only when the pause ends.
    public void CheckSyntax(string path, Func<string> getText)
    {
        if (!LocalSyntax.Supports(path)) return;
        if (_syntax.Remove(path, out var previous)) previous.Cancel();
        var pending = _syntax[path] = new CancellationTokenSource();
        _ = CheckAsync();

        async Task CheckAsync()
        {
            try
            {
                var token = pending.Token;
                await Task.Delay(280, token);
                var snapshot = getText();
                var errors = await Task.Run(() => LocalSyntax.Analyze(path, snapshot, token), token);
                token.ThrowIfCancellationRequested();
                var sources = _diagnostics.GetOrAdd(path, _ => new());
                if (errors.Count == 0)
                {
                    if (!sources.TryRemove(SyntaxSource, out _)) return;
                }
                else
                {
                    if (sources.TryGetValue(SyntaxSource, out var old) && old.SequenceEqual(errors)) return;
                    sources[SyntaxSource] = errors;
                }
                DiagnosticsChanged?.Invoke(path);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Services.BooLog.Error("analizar sintaxis", ex); }
            finally
            {
                if (_syntax.GetValueOrDefault(path) == pending) _syntax.Remove(path);
                pending.Dispose();
            }
        }
    }

    public async Task CloseAsync(string path)
    {
        if (_syntax.Remove(path, out var pending)) pending.Cancel();
        if (_diagnostics.TryGetValue(path, out var entries) && entries.TryRemove(SyntaxSource, out _))
            DiagnosticsChanged?.Invoke(path);
        _asleep.TryRemove(path, out _);
        if (_docs.TryRemove(path, out var state))
        {
            state.Cancel();
            if (_diagnostics.TryGetValue(path, out var sources))
            {
                foreach (var server in sources.Keys.Where(k => !k.StartsWith(BuildSource, StringComparison.Ordinal))) sources.TryRemove(server, out _);
                DiagnosticsChanged?.Invoke(path);
            }
            foreach (var c in state.All) await c.DidCloseAsync(path);
        }
    }

    // ───────────── Code errors ─────────────

    /// <summary>Per file and per server (each sends the whole list of its own).</summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, IReadOnlyList<LspDiagnostic>>> _diagnostics = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>That file's errors changed (called from another thread).</summary>
    public event Action<string>? DiagnosticsChanged;

    private const string BuildSource = "BooSight.Build";
    private void ClearBuildFile(string path)
    {
        if (!_diagnostics.TryGetValue(path, out var sources)) return;
        foreach (var key in sources.Keys.Where(k => k.StartsWith(BuildSource, StringComparison.Ordinal)))
            if (sources.TryRemove(key, out _)) DiagnosticsChanged?.Invoke(path);
    }

    public void SetBuildResults(string project, IEnumerable<(string File, LspDiagnostic Item)> items)
    {
        var key = BuildSource + project;
        foreach (var sources in _diagnostics.Values) sources.TryRemove(key, out _);
        foreach (var group in items.GroupBy(i => i.File, StringComparer.OrdinalIgnoreCase))
            _diagnostics.GetOrAdd(group.Key, _ => new())[key] = group.Select(i => i.Item).Distinct().ToList();
        DiagnosticsChanged?.Invoke(project);
    }

    private static IReadOnlyList<LspDiagnostic> Merge(IEnumerable<IReadOnlyList<LspDiagnostic>> sources) =>
        sources.SelectMany(l => l).DistinctBy(d => (d.Range.StartLine, d.Range.StartChar, d.Severity, d.Code, d.Message)).ToList();

    public IReadOnlyList<LspDiagnostic> DiagnosticsFor(string path) =>
        _diagnostics.TryGetValue(path, out var bySource) ? Merge(bySource.Values) : [];

    /// <summary>All files with errors or warnings.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<LspDiagnostic>> AllDiagnostics =>
        _diagnostics.Where(kv => !kv.Value.IsEmpty).ToDictionary(kv => kv.Key, kv => Merge(kv.Value.Values), StringComparer.OrdinalIgnoreCase);

    /// <summary>An open document's server, with the current text already sent (null if it has no server).</summary>
    public async Task<LspClient?> ClientForAsync(string path)
    {
        Touch();
        if (_asleep.ContainsKey(path)) await WakeAsync();
        if (!_docs.TryGetValue(path, out var state)) return null;
        await FlushAsync(path);
        return state.Client is { IsAlive: true } c ? c : null;
    }

    public bool IsOpen(string path) => _docs.ContainsKey(path) || _asleep.ContainsKey(path);

    public async ValueTask DisposeAsync()
    {
        foreach (var state in _docs.Values) state.Cancel();
        _docs.Clear();
        _asleep.Clear();
        foreach (var pending in _syntax.Values.ToArray()) pending.Cancel();
        _syntax.Clear();
        foreach (var t in _clients.Values)
            if (t.IsCompletedSuccessfully && t.Result is { } c) await c.DisposeAsync();
        _clients.Clear();
    }
}
