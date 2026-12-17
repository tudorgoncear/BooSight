using Boo.Services;
using Velopack;

namespace Boo;

/// <summary>
/// Entry point. Velopack goes first: when the installer or updater starts BooSight to install,
/// update or uninstall, it does its job and exits without opening any window.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main()
    {
        Perf.Mark("Main");
        // The release notes exported for the website (novedades.json) are always in Spanish: the website's translations
        // are separate. The guide for AIs (CONECTAR-BOOSIGHT.html) is always in English.
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--novedades")) Loc.UseOriginal();
        else if (args.Contains("--export")) Loc.UseEnglish();
        else Loc.Init();
        // The app used to be called Boo: first thing, before anything writes to the new folder, Boo's folder is copied.
        if (AppPaths.MigrateFromBoo()) BooLog.Info($"Data copied from {AppPaths.OldDataDir}");
        Prewarm.StartupProfile(); // what was compiled at last startup, precompiled on other cores
        VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => StartMenuShortcut.Remove())
            .Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
