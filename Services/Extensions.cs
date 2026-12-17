using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Windows;
using Boo.Extensibility;

namespace Boo.Services;

/// <summary>
/// Extensions: each .dll in the «extensions» folder next to BooSight.exe with a class implementing IBooExtension.
/// The open source build (GitHub) ships none; the official build ships the paid plans one (BooSight.Pro, private
/// repository). An extension that fails to load or start doesn't take BooSight down: it's logged and we carry on.
/// In development, BOOSIGHT_EXTENSIONS can point to another folder.
/// </summary>
public static class Extensions
{
    private static readonly List<IBooExtension> Loaded = [];
    private static readonly List<BooCommand> CommandList = [];

    /// <summary>The actions extensions have added (for the palette).</summary>
    public static IReadOnlyList<BooCommand> Commands => CommandList;

    public static IReadOnlyList<IBooExtension> All => Loaded;

    public static void Start(ExplanationStore store, SettingsStore settings)
    {
        var folders = new[] { Path.Combine(AppContext.BaseDirectory, "extensions"), Environment.GetEnvironmentVariable("BOOSIGHT_EXTENSIONS") }
            .Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (folders.Count == 0) return;

        var host = new Host(store, settings);
        // Only «BooSight.*.dll»: an extension's dependencies sit next to it, and those aren't looked at.
        foreach (var dll in folders.SelectMany(f => Directory.EnumerateFiles(f!, "BooSight.*.dll")))
        {
            if (Path.GetFileName(dll).Equals("BooSight.Extensibility.dll", StringComparison.OrdinalIgnoreCase)) continue; // the contract is provided by BooSight
            try
            {
                // Each extension in its own context, but the contract (and WPF, etc.) is BooSight's: otherwise their types wouldn't match.
                var context = new ExtensionContext(dll);
                var assembly = context.LoadFromAssemblyPath(dll);
                foreach (var type in assembly.GetExportedTypes().Where(t => typeof(IBooExtension).IsAssignableFrom(t) && !t.IsAbstract))
                {
                    var extension = (IBooExtension)Activator.CreateInstance(type)!;
                    if (extension.ContractVersion != Contract.Version)
                    {
                        BooLog.Info($"Extension {extension.Name}: built for another contract version ({extension.ContractVersion}, BooSight uses {Contract.Version}). Not loaded.");
                        continue;
                    }
                    extension.Start(host);
                    Loaded.Add(extension);
                    BooLog.Info($"Extension loaded: {extension.Name} ({extension.Id}) from {dll}");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                BooLog.Error($"load the extension {Path.GetFileName(dll)}", ex);
            }
        }
    }

    public static void Stop()
    {
        foreach (var e in Loaded)
            try { e.Stop(); } catch (Exception ex) { BooLog.Error($"close the extension {e.Name}", ex); }
    }

    /// <summary>
    /// Runs an extension action. If the plan doesn't include it, the account (with the plans) is shown instead of running it.
    /// </summary>
    public static void Run(BooCommand command, Window? owner)
    {
        if (command.Feature is { } feature && !Accounts.Has(feature))
        {
            Views.AccountWindow.Open(owner, needs: command.Title);
            return;
        }
        try { command.Run(owner); }
        catch (Exception ex) { BooLog.Error($"run «{command.Title}»", ex); Troubles.Report(new Trouble("ext:" + command.Id, Loc.F("“{0}” failed.", command.Title)) { Detail = ex.ToString() }); }
    }

    private sealed class ExtensionContext(string path) : AssemblyLoadContext(isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(path);

        protected override Assembly? Load(AssemblyName name)
        {
            // What BooSight already has (the contract, WPF, common libraries) is shared.
            if (Default.Assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(name, a.GetName())) is { } shared) return shared;
            return _resolver.ResolveAssemblyToPath(name) is { } own ? LoadFromAssemblyPath(own) : null;
        }
    }

    /// <summary>What an extension sees of BooSight.</summary>
    private sealed class Host : IBooHost
    {
        private readonly ExplanationStore _store;
        private readonly SettingsStore _settings;

        public Host(ExplanationStore store, SettingsStore settings)
        {
            _store = store;
            _settings = settings;
            store.ExplanationAdded += e => { UsageToday.AiWorked(); ExplanationAdded?.Invoke(Info(e)); };
            CrashReports.Reported += () => CrashReported?.Invoke();
        }

        // Without consent the reports stay in the data folder: the extension doesn't even see them.
        public IReadOnlyList<CrashReportInfo> PendingCrashReports() => _settings.Current.SendCrashReports != true ? [] : [.. CrashReports.Pending().Select(r => new CrashReportInfo(r.Id, r.Json))];
        public void CrashReportSent(string id) => CrashReports.Sent(id);
        public void CrashReportRejected(string id, int status) => CrashReports.Rejected(id, status);
        public event Action? CrashReported;
        public void SetFeedbackSender(Func<FeedbackInfo, Task<string?>> send) => Feedback.Sender = send;

        public string Version => typeof(App).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";
        public string DataDirectory => AppPaths.DataDir;
        public string Language => Loc.IsEnglish ? "en" : "es";
        public IAccount Account => Accounts.Current ?? Accounts.None.Instance;
        public void SetAccount(IAccount account) => Accounts.Set(account);
        public string? FavoriteProvider => _settings.Current.FavoriteProvider;
        public bool MaySend(string what) => what switch
        {
            "usage" => _settings.Current.SendUsage == true,
            "crashes" => _settings.Current.SendCrashReports == true,
            _ => false,
        };
        public UsageTodayInfo TodayUsage { get { var (p, s, a) = UsageToday.Snapshot(); return new UsageTodayInfo(p, s, a); } }
        public string? Protect(string? plain) => Secrets.Protect(plain);
        public string? Unprotect(string? cipher) => Secrets.Unprotect(cipher);
        public event Action<ExplanationInfo>? ExplanationAdded;

        public void AddCommand(BooCommand command)
        {
            CommandList.RemoveAll(c => c.Id == command.Id);
            CommandList.Add(command);
        }

        public IReadOnlyList<ExplanationInfo> Explanations(string? project = null) =>
            [.. _store.Items.Where(e => project is null || string.Equals(e.Project, project, StringComparison.OrdinalIgnoreCase)).Select(Info)];

        public void Notify(string message) =>
            Application.Current?.Dispatcher.Invoke(() => Troubles.Report(new Trouble("ext:" + message.GetHashCode(), message) { IsInfo = true }));
        public void Log(string message) => BooLog.Info(message);
        public void Error(string doing, Exception ex) => BooLog.Error(doing, ex);

        private static ExplanationInfo Info(Models.Explanation e) =>
            new(e.Id, e.Project, e.Title, e.Category, e.Layer, e.Decision, e.Reasoning, [.. e.Files], e.Agent, e.CreatedAt.LocalDateTime);
    }
}
