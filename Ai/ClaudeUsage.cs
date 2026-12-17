using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Boo.Ai;

/// <summary>A subscription limit: «Week» at 11%, resets on Nov 25 at 10:59.</summary>
public sealed record UsageLimit(string Label, int Percent, string? Resets);

/// <summary>
/// How much of the Claude subscription is left. Asks Claude Code with «/usage», which is a local command:
/// it doesn't call the model or spend messages (cost 0). Returns null if there's no Claude Code or it couldn't be read.
/// </summary>
public static partial class ClaudeUsage
{
    // «Current week (all models): 11% used · resets Nov 25, 10:59am (Europe/Madrid)»
    [GeneratedRegex(@"^\s*(Current [^:]+):\s*(\d+)%\s*used(?:\s*·\s*resets\s+(.+?))?\s*$", RegexOptions.Multiline)]
    private static partial Regex LimitLine();

    public static async Task<IReadOnlyList<UsageLimit>?> FetchAsync(CancellationToken ct = default)
    {
        if (ClaudeCodeProvider.Locate() is not { } exe) return null;
        try
        {
            // Its own folder: that way this query doesn't show among your projects' conversations.
            var dir = global::Boo.Services.AppPaths.In("usage-probe");
            Directory.CreateDirectory(dir);
            var output = new StringBuilder();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await ProcessRunner.RunAsync(exe, ["-p"], dir, "/usage", line => output.AppendLine(line), timeout.Token);
            var limits = Parse(output.ToString());
            return limits.Count > 0 ? limits : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    public static List<UsageLimit> Parse(string text) =>
        LimitLine().Matches(text).Select(m => new UsageLimit(
            Label(m.Groups[1].Value),
            int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            m.Groups[3].Success ? Resets(m.Groups[3].Value) : null)).ToList();

    /// <summary>«Current session» → «Session», «Current week (all models)» → «Week», «Current week (Opus)» → «Opus».</summary>
    private static string Label(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("Current session", StringComparison.OrdinalIgnoreCase)) return Loc.T("Session");
        var m = Regex.Match(s, @"\(([^)]+)\)");
        if (s.StartsWith("Current week", StringComparison.OrdinalIgnoreCase))
            return !m.Success || m.Groups[1].Value.Equals("all models", StringComparison.OrdinalIgnoreCase) ? Loc.T("Week") : m.Groups[1].Value;
        return s.Replace("Current ", "", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>«Nov 25, 10:59am (Europe/Madrid)» → «on Nov 25 at 10:59»; «3pm (…)» → «at 15:00».</summary>
    private static string Resets(string raw)
    {
        var s = Regex.Replace(raw, @"\s*\([^)]*\)\s*$", "").Trim();
        var en = CultureInfo.GetCultureInfo("en-US");
        var es = Loc.Culture;
        string[] withDate = ["MMM d, h:mmtt", "MMM d, htt", "MMM d"];
        string[] timeOnly = ["h:mmtt", "htt"];
        if (DateTime.TryParseExact(s, withDate, en, DateTimeStyles.AllowWhiteSpaces, out var d))
        {
            var date = d.ToString(Loc.T("MMM d"), es).TrimEnd('.');
            return s.Contains(':') || s.Contains("am", StringComparison.OrdinalIgnoreCase) || s.Contains("pm", StringComparison.OrdinalIgnoreCase)
                ? Loc.F("on {0} at {1:HH:mm}", date, d)
                : $"el {date}";
        }
        if (DateTime.TryParseExact(s, timeOnly, en, DateTimeStyles.AllowWhiteSpaces, out var t))
            return Loc.F("at {0:HH:mm}", t);
        return s;
    }
}
