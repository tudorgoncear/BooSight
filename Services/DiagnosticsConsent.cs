using System.Windows;
using System.Windows.Threading;
using Boo.Views;

namespace Boo.Services;

/// <summary>
/// The official version asks once, before sending anything, whether it may send the daily usage count and crash reports
/// (storing an identifier on the PC and sending what it measures needs consent: it isn't needed for BooSight to work).
/// Until the question is answered nothing is sent. Closing it without answering asks again next time.
/// </summary>
public static class DiagnosticsConsent
{
    public static void Schedule(SettingsStore settings)
    {
        if (Extensions.All.Count == 0) return; // built from source: there's nothing that sends
        if (settings.Current.SendUsage is not null && settings.Current.SendCrashReports is not null) return;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        timer.Tick += (_, _) =>
        {
            // Not on top of the first-run setup or another question: wait for them to close.
            if (Application.Current.Windows.OfType<Window>().Any(w => w is SetupWindow or BooDialog)) return;
            timer.Stop();
            Ask(settings);
        };
        timer.Start();
    }

    private static void Ask(SettingsStore settings)
    {
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        var answer = BooDialog.Show(owner, DialogTone.Question, Loc.T("Help improve BooSight?"),
            Loc.T("BooSight can send its author a usage count once a day (a random ID for this PC, versions, language, your AI provider and how many times you used it) and, if it fails, a crash report with no paths or names of yours. Never your code, your prompts or your explanations. Nothing is sent until you choose, and you can change it any time in Settings › About."),
            [new(Loc.T("Don't send"), 0), new(Loc.T("Send them"), 1, DialogButtonKind.Primary)], cancelResult: -1);
        if (answer < 0) return;
        Set(settings, answer == 1, answer == 1);
    }

    public static void Set(SettingsStore settings, bool? usage, bool? crashes)
    {
        var next = settings.Current.Copy();
        if (usage is not null) next.SendUsage = usage;
        if (crashes is not null) next.SendCrashReports = crashes;
        settings.Save(next);
        BooLog.Info($"Consent: usage count {next.SendUsage}, crash reports {next.SendCrashReports}");
    }
}
