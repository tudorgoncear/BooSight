using System.Runtime.InteropServices;
using Boo.Extensibility;

namespace Boo.Services;

/// <summary>
/// Problems and ideas the user sends from BooSight. Whoever knows how to send them (the official build's extension)
/// registers in <see cref="Sender"/>; without it, the dialog lets you copy the text to paste it on GitHub.
/// </summary>
public static class Feedback
{
    /// <summary>Set by the extension. Returns null if it arrived, or the problem in one sentence.</summary>
    public static Func<FeedbackInfo, Task<string?>>? Sender { get; set; }

    public static bool DevelopmentMode
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable("BOOSIGHT_INFORMES") != "1";
#else
            return false;
#endif
        }
    }

    public static bool CanSend => !DevelopmentMode && Sender is not null;

    public static async Task<string?> SendAsync(FeedbackInfo info)
    {
        if (DevelopmentMode || Sender is not { } send) return Loc.T("This version of BooSight can't send it.");
        try { return await send(info); }
        catch (Exception ex)
        {
            BooLog.Error("send feedback", ex);
            return Loc.T("Couldn't send it. Try again in a moment.");
        }
    }

    /// <summary>What helps understand it: versions, language and, for a problem, the end of the log (no paths, user or emails).</summary>
    public static string Technical(bool withLog)
    {
        var v = typeof(Feedback).Assembly.GetName().Version;
        var lines = new List<string>
        {
            $"BooSight {v?.Major}.{v?.Minor}.{v?.Build}",
            $"Windows {Environment.OSVersion.Version.Build} · {RuntimeInformation.FrameworkDescription} · {(Loc.IsEnglish ? "en" : "es")}",
        };
        if (withLog && CrashReports.Scrub(CrashReports.LogTail(25)) is { Length: > 0 } log) lines.Add("Registro:\n" + log);
        return string.Join("\n", lines);
    }
}
