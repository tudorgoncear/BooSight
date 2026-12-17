using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Boo.Workspace;

/// <summary>
/// The built-in browser when it isn't visible (panel closed or window minimised): the page goes to minimum usage
/// and, if it stays hidden a while, it's paused (no scripts or timers). When shown again, or if the AI
/// needs the page, it wakes up exactly as it was.
/// </summary>
public partial class BrowserView
{
    private DispatcherTimer? _restTimer;
    private bool _resting;

    private DispatcherTimer RestTimer
    {
        get
        {
            if (_restTimer is null)
            {
                _restTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
                _restTimer.Tick += async (_, _) => { _restTimer.Stop(); await SuspendAsync(); };
            }
            return _restTimer;
        }
    }

    /// <summary>Not visible: low memory now, and paused after 45 s if it's still hidden.</summary>
    public void Rest()
    {
        if (!_webReady || Web.CoreWebView2 is not { } core) return;
        try { core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low; } catch { /* WebView2 antiguo */ }
        _resting = true;
        RestTimer.Stop();
        RestTimer.Start();
    }

    private async Task SuspendAsync()
    {
        if (!_resting || Web.CoreWebView2 is not { } core || core.IsSuspended) return;
        // Not while the AI is working: it may be using the page (screenshots, console…). Check again later.
        if (_vm.IsBusy) { RestTimer.Start(); return; }
        try { await core.TrySuspendAsync(); }
        catch { /* la página aún se ve (ventana minimizada): se queda solo con memoria baja */ }
    }

    /// <summary>Visible again, or the AI needs it: normal memory and out of the pause.</summary>
    public void Wake()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(Wake); return; }
        _restTimer?.Stop();
        if (!_resting) return;
        _resting = false;
        if (Web.CoreWebView2 is not { } core) return;
        try
        {
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            if (core.IsSuspended) core.Resume();
        }
        catch { }
        // The AI woke it with the panel closed: when it stops using it, back to rest.
        if (!IsVisible) Dispatcher.BeginInvoke(Rest, DispatcherPriority.ApplicationIdle);
    }
}
