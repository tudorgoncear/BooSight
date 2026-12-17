using System.Reflection;
using System.Windows;
using Velopack;

namespace Boo.Services;

/// <summary>
/// Automatic updates (Velopack). At startup, and then every few hours, checks the server for a new
/// version; if there is one, downloads it in the background and asks whether to restart now. If you say no, it installs itself when BooSight closes.
/// Only works in a BooSight installed with Setup.exe: built from source (bin\Debug) it does nothing.
/// </summary>
public static class Updater
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(4);
    private static UpdateManager? _manager;
    private static UpdateInfo? _ready;   // downloaded and waiting to be installed
    private static bool _asked;           // already asked about this version
    private static int _checking;
    private static bool _lastFailed;      // the last check couldn't reach the server

    /// <summary>
    /// While a new version is downloading: the text («Downloading BooSight 1.0.2 · 12 of 48 MB») and the real percentage.
    /// (null, 0) when done.
    /// </summary>
    public static event Action<string?, double>? Progress;

    /// <summary>The server folder with the versions (BooUpdateUrl in the .csproj, baked into BooSight.exe).</summary>
    public static string? Url { get; } = typeof(Updater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "BooUpdateUrl")?.Value is { Length: > 0 } u && !u.Contains("TU-SERVIDOR") ? u : null;

    public static void Start(Application app)
    {
        if (Url is null) return;
        try
        {
            // The numbering restarted at 0.1.0 with the Early Preview: the 1.x installs from before must still move to
            // it, so a lower version on the server counts as an update.
            var manager = new UpdateManager(Url, new UpdateOptions { AllowVersionDowngrade = true });
            if (!manager.IsInstalled) return; // running from bin\Debug: nothing to update
            _manager = manager;
        }
        catch (Exception ex)
        {
            BooLog.Error("updates (startup)", ex);
            return;
        }

        _ = CheckAsync(app);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = Every };
        timer.Tick += (_, _) => _ = CheckAsync(app);
        timer.Start();
    }

    private static async Task CheckAsync(Application app)
    {
        if (_manager is null || _ready is not null || Interlocked.Exchange(ref _checking, 1) == 1) return;
        _lastFailed = false;
        try
        {
            var info = await _manager.CheckForUpdatesAsync();
            if (info is null) return;
            var version = info.TargetFullRelease.Version;
            // With patches (deltas) less than the whole version is downloaded: the total is what really gets downloaded.
            long total = info.DeltasToTarget is { Length: > 0 } deltas ? deltas.Sum(d => d.Size) : info.TargetFullRelease.Size;
            void Report(int percent) => Progress?.Invoke(total > 0
                ? Loc.F("Downloading BooSight {0} · {1}", version, Honest.Of(total * percent / 100, total))
                : Loc.F("Downloading BooSight {0} · {1}%", version, percent), percent);
            Report(0);
            try { await _manager.DownloadUpdatesAsync(info, Report); }
            finally { Progress?.Invoke(null, 0); }
            _ready = info;
            BooLog.Info($"Update downloaded: BooSight {info.TargetFullRelease.Version}");
            // Going back (the maintainer re-published an earlier version because the latest one failed): no release notes.
            var notes = info.IsDowngrade ? [] : await NotesAsync(info.TargetFullRelease.Version.ToString());
            app.Dispatcher.Invoke(() => Offer(app, info, notes));
        }
        catch (Exception ex)
        {
            // No internet, server down…: try again at the next check.
            BooLog.Error("updates", ex);
            _lastFailed = true;
        }
        finally { Interlocked.Exchange(ref _checking, 0); }
    }

    /// <summary>«Check for updates» (Settings › About): checks now and says the result in one sentence.</summary>
    public static async Task<string> CheckNowAsync(Application app)
    {
        if (_manager is null)
            return Loc.T("This copy doesn't update itself: it's a development build or wasn't installed with the installer.");
        if (_ready is not null)
            return Loc.F("BooSight {0} is already downloaded: it installs when you close BooSight.", _ready.TargetFullRelease.Version);
        if (Volatile.Read(ref _checking) == 1)
            return Loc.T("Already checking. If there's a new version, you'll see it downloading below.");
        await CheckAsync(app);
        if (_ready is not null)
            return _ready.IsDowngrade
                ? Loc.F("BooSight goes back to {0}, the previous stable version. It installs when you close BooSight.", _ready.TargetFullRelease.Version)
                : Loc.F("There's a new version: BooSight {0}. It installs when you close BooSight.", _ready.TargetFullRelease.Version);
        return _lastFailed ? Loc.T("Couldn't check. Are you online? It tries again by itself every 4 hours.")
                           : Loc.T("You have the latest version.");
    }

    /// <summary>
    /// What the new version brings (and any in between), from the website's release notes page, in
    /// BooSight's language. Offline or on failure, empty: the notice says so and the notes show on Home after updating.
    /// </summary>
    private static async Task<List<ReleaseNote>> NotesAsync(string target)
    {
        try
        {
            if (Url is null || !Version.TryParse(target.Split('-', '+')[0], out var to)) return [];
            var site = new Uri(Url).GetLeftPart(UriPartial.Authority);
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            var json = await http.GetStringAsync($"{site}/{(Loc.IsEnglish ? "novedades.en.json" : "novedades.json")}");
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var list = new List<(Version V, ReleaseNote Note)>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                string S(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
                if (!Version.TryParse(S("version"), out var v) || v <= NewsFeed.Current || v > to) continue;
                var points = e.TryGetProperty("points", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? p.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
                list.Add((v, new ReleaseNote(S("version"), S("date"), S("title"), points)));
            }
            return [.. list.OrderByDescending(x => x.V).Select(x => x.Note)];
        }
        catch (Exception ex) { BooLog.Error("updates (release notes)", ex); return []; }
    }

    private static void Offer(Application app, UpdateInfo info, List<ReleaseNote> notes)
    {
        if (_asked || _manager is null) return;
        _asked = true;
        var version = info.TargetFullRelease.Version.ToString();
        var answer = info.IsDowngrade
            ? Views.BooDialog.Show(null, Views.DialogTone.Update, Loc.F("BooSight goes back to {0}", version),
                Loc.F("Version {0} had a problem, so BooSight returns to {1}, the previous stable version. Your projects and settings stay as they are. Restart now, or it will install itself when you close BooSight.", NewsFeed.Current, version),
                [new(Loc.T("Later"), 0), new(Loc.T("Restart now"), 1, Views.DialogButtonKind.Primary)], cancelResult: 0)
            : Views.BooDialog.Show(null, Views.DialogTone.Update, Loc.F("BooSight {0} is here", version),
                Loc.T("It's downloaded and ready. Restart to try it out; if you're in the middle of something, it will install itself when you close BooSight."),
                [new(Loc.T("Later"), 0), new(Loc.T("Restart and update"), 1, Views.DialogButtonKind.Primary)],
                Views.BooDialog.ReleaseNotes(NewsFeed.Current.ToString(), version, notes), width: 580, cancelResult: 0);
        if (answer != 1) return;

        // First of all, the open projects: that way unsaved work is asked about (and «Cancel» really cancels).
        foreach (var project in app.Windows.OfType<Workspace.WorkspaceWindow>().ToList())
        {
            project.Close();
            if (project.IsLoaded && project.IsVisible) return; // chose not to close: it will install when BooSight closes
        }

        try
        {
            // The updater waits for BooSight to close properly (server stopped, agent processes stopped),
            // installs and reopens BooSight.
            _manager.WaitExitThenApplyUpdates(info.TargetFullRelease, silent: true, restart: true);
            _ready = null;
            app.Shutdown();
        }
        catch (Exception ex)
        {
            BooLog.Error("updates (restart)", ex);
            Views.BooDialog.Info(null, Loc.T("Couldn't restart"), Loc.T("The new version will install when you close BooSight."), tone: Views.DialogTone.Warning);
        }
    }

#if DEBUG
    /// <summary>To test the notice without publishing: with the website's release notes up to that version.</summary>
    public static async Task DevOfferAsync(string version)
    {
        var notes = await NotesAsync(version);
        if (notes.Count == 0) notes = [.. NewsFeed.Releases.Take(2)];
        Views.BooDialog.Show(null, Views.DialogTone.Update, Loc.F("BooSight {0} is here", version),
            Loc.T("It's downloaded and ready. Restart to try it out; if you're in the middle of something, it will install itself when you close BooSight."),
            [new(Loc.T("Later"), 0), new(Loc.T("Restart and update"), 1, Views.DialogButtonKind.Primary)],
            Views.BooDialog.ReleaseNotes("1.5.7", version, notes), width: 580, cancelResult: 0);
    }
#endif

    /// <summary>When BooSight closes: if a version has been downloaded, install it now (without reopening BooSight).</summary>
    public static void ApplyOnExit()
    {
        if (_manager is null || _ready is null) return;
        try { _manager.WaitExitThenApplyUpdates(_ready.TargetFullRelease, silent: true, restart: false); }
        catch (Exception ex) { BooLog.Error("updates (on close)", ex); }
    }
}
