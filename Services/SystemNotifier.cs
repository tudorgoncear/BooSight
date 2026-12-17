using System.Security;
using Boo.Models;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Boo.Services;

/// <summary>
/// Windows notifications (the corner ones, kept in the notification centre) when a new
/// explanation arrives. They use BooSight's identity (the Start menu shortcut's): without it Windows doesn't show them.
/// Clicking one, <see cref="Activated"/> says which explanation to open.
/// </summary>
public static class SystemNotifier
{
    public const string AppId = "BooSight.Desktop";

    /// <summary>This explanation's notification was clicked (id). Arrives from another thread.</summary>
    public static event Action<string>? Activated;

    // Notifications still on screen: if nobody holds on to them, the «clicked» event is lost.
    private static readonly List<ToastNotification> Alive = [];

    public static void ShowExplanation(Explanation e)
    {
        try
        {
            static string X(string? s) => SecurityElement.Escape(s ?? "") ?? "";
            var why = e.Reasoning.ReplaceLineEndings(" ").Trim();
            if (why.Length > 160) why = why[..157].TrimEnd() + Loc.T("…");
            var who = string.IsNullOrWhiteSpace(e.Agent) ? e.Project : $"{e.Project} · {e.Agent}";

            var xml = new XmlDocument();
            xml.LoadXml($"""
                <toast launch="explanation={X(e.Id)}">
                  <visual>
                    <binding template="ToastGeneric">
                      <text>{X(Loc.T("New explanation · ") + e.Project)}</text>
                      <text>{X(e.Title)}</text>
                      <text>{X(why)}</text>
                      <text placement="attribution">{X(who)}</text>
                    </binding>
                  </visual>
                </toast>
                """);

            var toast = new ToastNotification(xml) { Tag = e.Id, Group = "explicaciones" };
            toast.Activated += (_, _) => { Forget(toast); Activated?.Invoke(e.Id); };
            toast.Dismissed += (_, _) => Forget(toast);
            toast.Failed += (_, _) => Forget(toast);
            lock (Alive)
            {
                Alive.Add(toast);
                if (Alive.Count > 20) Alive.RemoveAt(0);
            }
            ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
        }
        catch (Exception ex)
        {
            // No notifications (Windows has them off, the shortcut is missing…): BooSight keeps working the same.
            BooLog.Error("system notification", ex);
        }
    }

    /// <summary>A notice that isn't an explanation (the AI is waiting for a permission, you got an answer). When clicked, onClick (on the UI thread).</summary>
    public static void ShowNotice(string title, string text, Action? onClick = null)
    {
        try
        {
            static string X(string? s) => SecurityElement.Escape(s ?? "") ?? "";
            var xml = new XmlDocument();
            xml.LoadXml($"""
                <toast>
                  <visual>
                    <binding template="ToastGeneric">
                      <text>{X(title)}</text>
                      <text>{X(text)}</text>
                    </binding>
                  </visual>
                </toast>
                """);
            var toast = new ToastNotification(xml) { Group = "notices" };
            toast.Activated += (_, _) => { Forget(toast); if (onClick is not null) System.Windows.Application.Current?.Dispatcher.InvokeAsync(onClick); };
            toast.Dismissed += (_, _) => Forget(toast);
            toast.Failed += (_, _) => Forget(toast);
            lock (Alive) { Alive.Add(toast); if (Alive.Count > 20) Alive.RemoveAt(0); }
            ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
        }
        catch (Exception ex) { BooLog.Error("system notification", ex); }
    }

    /// <summary>How many BooSight notifications are in Windows' notification centre.</summary>
    public static int HistoryCount() => ToastNotificationManager.History.GetHistory(AppId).Count;

    private static void Forget(ToastNotification toast)
    {
        lock (Alive) Alive.Remove(toast);
    }
}
