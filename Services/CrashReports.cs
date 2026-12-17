using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Boo.Services;

/// <summary>
/// Crash reports: when something blows up (an unexpected error, a task failing with nobody awaiting it, a close
/// due to a serious failure) or BooSight didn't close properly last time, a report is saved in
/// %LocalAppData%\BooSight\informes\pendientes. Whoever knows how to send it (the official build's extension) sends and deletes it;
/// without it they stay there (30 at most) and never leave the machine.
/// No personal data: paths are reduced to the file name, the Windows user and emails are removed.
/// It carries the error type, the message, the stack, what was being done, and the BooSight, Windows and .NET versions.
/// </summary>
public static partial class CrashReports
{
    private const int MaxPending = 30;
    private static readonly object Gate = new();
    private static readonly DateTime Started = DateTime.UtcNow;

    public static string Folder => AppPaths.In("informes");
#if DEBUG
    // Development builds' reports go elsewhere: the installed version (same data folder) doesn't send them.
    private static string PendingDir => Path.Combine(Folder, "pendientes-desarrollo");
#else
    private static string PendingDir => Path.Combine(Folder, "pendientes");
#endif
    private static string SessionFile => Path.Combine(Folder, $"sesion-{Environment.ProcessId}.json");

    /// <summary>There's a new report (may arrive from any thread).</summary>
    public static event Action? Reported;

    private static string Version => typeof(CrashReports).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    /// <summary>
    /// Saves a report. <paramref name="kind"/>: «fallo» (BooSight stays open), «arranque», «tarea», «cierre» (a failure
    /// that closes BooSight) or «cierre-inesperado». If the same failure repeats the same day, it just counts once more.
    /// </summary>
    public static bool Report(string kind, Exception? ex, string? context = null, bool fatal = false, int occurrences = 1)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(PendingDir);
                var signature = Signature(kind, ex);
                var path = Path.Combine(PendingDir, $"{DateTime.UtcNow:yyyyMMdd}-{signature}.json");
                if (File.Exists(path))
                {
                    var existing = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                    existing["veces"] = (existing["veces"]?.GetValue<int>() ?? 1) + occurrences;
                    WriteReport(path, existing);
                }
                else
                {
                    if (Directory.GetFiles(PendingDir, "*.json").Length >= MaxPending) return false;
                    var report = new JsonObject
                    {
                        ["id"] = Guid.NewGuid().ToString("N"),
                        ["tipo"] = kind,
                        ["firma"] = signature,
                        ["version"] = Version,
                        ["windows"] = Environment.OSVersion.Version.Build,
                        ["runtime"] = RuntimeInformation.FrameworkDescription,
                        ["idioma"] = Loc.IsEnglish ? "en" : "es",
                        ["fecha"] = DateTime.UtcNow.ToString("O"),
                        ["excepcion"] = ex?.GetType().FullName,
                        ["mensaje"] = Cut(Scrub(ex?.Message), 2000),
                        ["pila"] = Cut(Scrub(ex?.ToString()), 20000),
                        ["contexto"] = Cut(Scrub(context), 8000),
                        ["veces"] = occurrences,
                        ["minutos"] = (int)(DateTime.UtcNow - Started).TotalMinutes,
                        ["memoria"] = (int)(Environment.WorkingSet / (1024 * 1024)),
                    };
                    WriteReport(path, report);
                }
                // If the failure closes BooSight, the session is already explained: on reopening it doesn't count as an «unexpected close».
                if (fatal) TryDelete(SessionFile);
            }
            try { Reported?.Invoke(); }
            catch (Exception exSend) { BooLog.Error("notify pending report", exSend); }
            return true;
        }
        catch (Exception exSave) { BooLog.Error("save crash report", exSave); return false; }
    }

    private static void WriteReport(string path, JsonObject report)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, report.ToJsonString());
        File.Move(temp, path, overwrite: true);
    }

    public static void Rejected(string id, int status)
    {
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..")) return;
        lock (Gate)
        {
            try
            {
                var dir = Path.Combine(PendingDir, "rechazados");
                Directory.CreateDirectory(dir);
                var dest = Path.Combine(dir, $"{id}-{DateTime.UtcNow:HHmmssfff}-{status}.json");
                File.Move(Path.Combine(PendingDir, id + ".json"), dest);
                BooLog.Info($"Report {id} kept in rejected (code {status}).");
                foreach (var old in Directory.GetFiles(dir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Skip(MaxPending))
                    TryDelete(old);
            }
            catch (Exception ex) { BooLog.Error("keep rejected report", ex); }
        }
    }

    /// <summary>Reports saved and not yet sent: (identifier, JSON).</summary>
    public static IReadOnlyList<(string Id, string Json)> Pending()
    {
        try
        {
            if (!Directory.Exists(PendingDir)) return [];
            return [.. Directory.GetFiles(PendingDir, "*.json").Order().Select(f => (Path.GetFileNameWithoutExtension(f), File.ReadAllText(f)))];
        }
        catch { return []; }
    }

    /// <summary>Already sent: delete it.</summary>
    public static void Sent(string id)
    {
        if (id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..")) return;
        lock (Gate) TryDelete(Path.Combine(PendingDir, id + ".json"));
    }

    // ───────────── Did it close properly last time? ─────────────

    /// <summary>
    /// On opening: record that this session is open (deleted on a proper close). If another session's marker is left and it's no longer
    /// running, that one ended abruptly (a failure that couldn't even be logged, running out of memory, being force-closed…).
    /// </summary>
    public static void StartSession()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            foreach (var file in Directory.GetFiles(Folder, "sesion-*.json"))
            {
                if (file == SessionFile) continue;
                JsonObject? info = null;
                try { info = JsonNode.Parse(File.ReadAllText(file))?.AsObject(); } catch (JsonException) { }
                int pid = info?["pid"]?.GetValue<int>() ?? 0;
                var started = DateTime.TryParse(info?["inicio"]?.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var s) ? s : DateTime.MinValue;
                if (StillRunning(pid, started)) continue;
                TryDelete(file);
                var minutes = info?["ultimaSenal"]?.GetValue<string>() is { } last && DateTime.TryParse(last, null, System.Globalization.DateTimeStyles.RoundtripKind, out var l)
                    ? (int)(l - started).TotalMinutes : -1;
                Report("cierre-inesperado", null,
                    $"The previous session (version {info?["version"]?.GetValue<string>() ?? "?"}, open for at least {Math.Max(0, minutes)} min) ended without closing properly.\n"
                    + "Last lines of the log:\n" + LogTail(40));
            }
            WriteSession();
        }
        catch { }
    }

    /// <summary>Every few minutes: that way we roughly know how long it had been open if it ends abruptly.</summary>
    public static void Heartbeat() { try { if (File.Exists(SessionFile)) WriteSession(); } catch { } }

    /// <summary>On a proper close.</summary>
    public static void EndSession() => TryDelete(SessionFile);

    private static void WriteSession()
    {
        using var me = Process.GetCurrentProcess();
        File.WriteAllText(SessionFile, new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["version"] = Version,
            ["inicio"] = me.StartTime.ToUniversalTime().ToString("O"),
            ["ultimaSenal"] = DateTime.UtcNow.ToString("O"),
        }.ToJsonString());
    }

    private static bool StillRunning(int pid, DateTime started)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            // The same number may already belong to another program: it must have started at the same time.
            return Math.Abs((p.StartTime.ToUniversalTime() - started).TotalSeconds) < 5;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    internal static string LogTail(int lines)
    {
        try
        {
            var log = AppPaths.In("boosight.log");
            if (!File.Exists(log)) return "";
            using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            return string.Join("\n", reader.ReadToEnd().Split('\n').TakeLast(lines).Select(l => l.TrimEnd('\r')));
        }
        catch { return ""; }
    }

    // ───────────── No personal data ─────────────

    /// <summary>
    /// What leaves the PC in a crash report or with «Report a problem» carries nothing of yours: no keys or tokens,
    /// no addresses of your servers or apps, no paths or names of your files (BooSight's own source files in the
    /// stack keep their name, to know where it failed), no project names, no Windows user, computer name or emails.
    /// </summary>
    internal static string? Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = Url().Replace(text, m => PublicHosts.Contains(m.Groups["host"].Value.ToLowerInvariant())
            ? m.Groups["scheme"].Value + "://" + m.Groups["host"].Value + "/…" : "<url>");
        text = AbsolutePath().Replace(text, m =>
        {
            var name = m.Value.Split('\\', '/').Last(p => p.Length > 0);
            // «at Boo.X.Y() in C:\…\Workspace\File.cs:line 12»: BooSight's code. Any other path: only the kind of file.
            bool ownCode = m.Index >= 4 && text.AsSpan(m.Index - 4, 4) is " in " or " en ";
            return "…\\" + (ownCode ? name : "<archivo>" + Path.GetExtension(name));
        });
        text = SecretToken().Replace(text, "<secreto>"); // after paths and URLs: a long file name isn't a key
        text = Workspace.WorkspaceViewModel.MaskChatSecrets(text);
        text = Email().Replace(text, "<correo>");
        foreach (var project in ProjectNames())
            text = Regex.Replace(text, @"(?<![\w-])" + Regex.Escape(project) + @"(?![\w-])", "<proyecto>", RegexOptions.IgnoreCase);
        var user = Environment.UserName;
        if (user.Length >= 3) text = Regex.Replace(text, @"\b" + Regex.Escape(user) + @"\b", "<usuario>", RegexOptions.IgnoreCase);
        var machine = Environment.MachineName;
        if (machine.Length >= 3) text = Regex.Replace(text, @"\b" + Regex.Escape(machine) + @"\b", "<equipo>", RegexOptions.IgnoreCase);
        return text;
    }

    /// <summary>The same failure in the same place, the same signature: the type and the first stack methods (no lines or paths).</summary>
    private static string Signature(string kind, Exception? ex)
    {
        var root = ex;
        while (root is { InnerException: { } inner } && root is AggregateException or System.Reflection.TargetInvocationException) root = inner;
        var frames = (root?.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("at ") || l.StartsWith("en "))
            .Select(l => Regex.Replace(l, @"\s+(in|en)\s+.*$", "")).Take(6);
        var key = kind + "|" + (root?.GetType().FullName ?? "") + "|" + string.Join("|", frames);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
    }

    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..max] + "…";

    private static void TryDelete(string path) { try { File.Delete(path); } catch { } }

    // Folders with spaces included («C:\Users\Ana Pérez\Bank X\Payment.cs» → «…\Payment.cs»): it used to cut at the space
    // and the person's or client's name stayed in the report.
    [GeneratedRegex(@"(?:[A-Za-z]:\\|\\\\)(?:[^\\\r\n""'<>|*?:]+\\)*[^\\\s""'<>|*?:]+|/(?:Users|home)/[^\s""'<>|*?:]+")]
    private static partial Regex AbsolutePath();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    /// <summary>Keys and tokens by their shape: OpenAI/Anthropic, GitHub, Google, Slack, JWT, «Bearer …» and any long random string.</summary>
    [GeneratedRegex(@"(?i)\bbearer\s+\S+|\b(?:sk-(?:ant-)?[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_\-]{30,}|xox[abprs]-[A-Za-z0-9\-]{10,}|eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,})|(?<![\w\\/.])[A-Za-z0-9+/_\-]{40,}={0,2}")]
    private static partial Regex SecretToken();

    [GeneratedRegex(@"(?<scheme>https?|wss?)://(?<host>[A-Za-z0-9.\-]+)(?::\d+)?[^\s'""<>«»]*")]
    private static partial Regex Url();

    /// <summary>Addresses whose host can stay (they say which service failed, nothing about you). Any other becomes «&lt;url&gt;».</summary>
    private static readonly HashSet<string> PublicHosts =
    [
        "boosight.com", "boo.goncear.es", "localhost", "127.0.0.1", "api.anthropic.com", "claude.ai", "api.openai.com", "chatgpt.com",
        "generativelanguage.googleapis.com", "github.com", "api.github.com", "api.nuget.org", "registry.npmjs.org", "ollama.com",
        "go.microsoft.com", "download.eclipse.org",
    ];

    /// <summary>BooSight's own names (its namespaces are in every stack): never taken as a project's name.</summary>
    private static readonly HashSet<string> OwnNames = new(["Boo", "BooSight", "BooSight.Pro"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Folder names of the projects opened in BooSight (3+ letters), so they don't appear in what's sent.</summary>
    private static IEnumerable<string> ProjectNames()
    {
        try
        {
            return Workspace.WorkspaceSessionStore.KnownRoots().Select(r => Path.GetFileName(r.TrimEnd('\\', '/')))
                .Where(n => n.Length >= 3 && !OwnNames.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length).ToList();
        }
        catch (Exception) { return []; }
    }
}
