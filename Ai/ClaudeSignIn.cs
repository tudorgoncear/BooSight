using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Boo.Services;

namespace Boo.Ai;

/// <summary>
/// Is Claude Code still signed in? Asks it with «claude auth status --json», which only reads its local state (no
/// network, no cost). If the session expired, a notice with «Sign in» shows in every BooSight window right away,
/// instead of finding out when the first message fails; and if it's about to expire, it says so beforehand.
/// Runs at startup, every 30 minutes, and after signing in.
/// </summary>
public static class ClaudeSignIn
{
    private static int _running;

    public static async Task CheckAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        try
        {
            var agent = AgentInstaller.All[0];
            // Someone who has never signed in to Claude Code (or doesn't have it) isn't told to.
            if (ClaudeCodeProvider.Locate() is not { } exe || AgentInstaller.IsLoggedIn(agent) != true) { Troubles.Resolve(Doctor.ClaudeSignInId); return; }

            var output = new StringBuilder();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var dir = AppPaths.In("usage-probe");
            Directory.CreateDirectory(dir);
            await ProcessRunner.RunAsync(exe, ["auth", "status", "--json"], dir, "", line => output.AppendLine(line), timeout.Token);

            using var json = JsonDocument.Parse(output.ToString());
            var root = json.RootElement;
            if (!root.TryGetProperty("loggedIn", out var logged)) return; // an answer it doesn't recognise: says nothing
            if (logged.ValueKind == JsonValueKind.False)
            {
                // You had signed in (there are credentials): so it has expired.
                Troubles.Report(Doctor.ClaudeSignInTrouble(Loc.F("Your {0} session has expired: sign in again to keep using it.", agent.Name), null));
                return;
            }
            if (ExpiresAt(root) is { } when && when - DateTime.Now < TimeSpan.FromHours(24))
            {
                Troubles.Report(Doctor.ClaudeSignInTrouble(
                    Loc.F("Your {0} session expires {1}: sign in again so you don't get cut off halfway.", agent.Name,
                        when.Date == DateTime.Today ? Loc.F("today at {0:HH:mm}", when) : Loc.F("tomorrow at {0:HH:mm}", when)), null));
                return;
            }
            Troubles.Resolve(Doctor.ClaudeSignInId);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            BooLog.Info("claude auth status: " + ex.Message);
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }

    /// <summary>«loginExpiresAt»: a date or milliseconds since 1970, depending on the version.</summary>
    private static DateTime? ExpiresAt(JsonElement root)
    {
        if (!root.TryGetProperty("loginExpiresAt", out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var ms))
            return DateTimeOffset.FromUnixTimeMilliseconds(ms < 100_000_000_000 ? ms * 1000 : ms).LocalDateTime;
        if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d))
            return d.LocalDateTime;
        return null;
    }
}
