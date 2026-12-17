using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace Boo.Services;

/// <summary>
/// The built-in browser (WebView2): one configuration for all of BooSight, with its data in BooSight's folder.
///
/// If it fails at startup with 0x8007139F («the group or resource is not in the correct state») there's already a
/// browser open in that folder with another configuration: another BooSight (one from before an update, or one opened as administrator),
/// or WebView2 updated in the meantime. Then another folder is used and it retries with a new control.
/// </summary>
public static class WebViews
{
    private static Task<CoreWebView2Environment>? _environment;
    private static int _attempt;

    public static Task<CoreWebView2Environment> EnvironmentAsync() =>
        _environment ??= CoreWebView2Environment.CreateAsync(null, AppPaths.In(_attempt == 0 ? "webview2" : $"webview2-{_attempt + 1}"));

    /// <summary>That folder's browser has another configuration (or has closed): another one must be used.</summary>
    public static bool IsWrongState(Exception ex) =>
        ex.HResult == unchecked((int)0x8007139F) || ex.InnerException?.HResult == unchecked((int)0x8007139F);

    /// <summary>
    /// Starts <paramref name="web"/>'s browser. If the folder is taken with another configuration, it switches folders,
    /// puts a new control in the same place and starts it: that's why it returns the control to use from now on.
    /// </summary>
    public static async Task<T> InitAsync<T>(T web, Func<T> fresh) where T : FrameworkElement
    {
        for (int tries = 0; ; tries++)
        {
            try
            {
                await Ensure(web, await EnvironmentAsync());
                return web;
            }
            catch (Exception ex) when (IsWrongState(ex) && tries < 2)
            {
                BooLog.Error($"start the built-in browser (folder taken by another configuration; trying another)", ex);
                _attempt++;
                _environment = null;
                var next = fresh();
                Replace(web, next);
                web = next;
            }
        }
    }

    private static Task Ensure(FrameworkElement web, CoreWebView2Environment env) => web switch
    {
        Microsoft.Web.WebView2.Wpf.WebView2 w => w.EnsureCoreWebView2Async(env),
        Microsoft.Web.WebView2.Wpf.WebView2CompositionControl c => c.EnsureCoreWebView2Async(env),
        _ => throw new ArgumentException("Not a WebView2", nameof(web)),
    };

    /// <summary>The new control, where the old one was (with its grid position, margins and visibility).</summary>
    private static void Replace(FrameworkElement old, FrameworkElement next)
    {
        next.Visibility = old.Visibility;
        next.Margin = old.Margin;
        Grid.SetRow(next, Grid.GetRow(old)); Grid.SetColumn(next, Grid.GetColumn(old));
        Grid.SetRowSpan(next, Grid.GetRowSpan(old)); Grid.SetColumnSpan(next, Grid.GetColumnSpan(old));
        switch (old.Parent)
        {
            case Panel p:
                var i = p.Children.IndexOf(old);
                p.Children.RemoveAt(i);
                p.Children.Insert(i, next);
                break;
            case Decorator d: d.Child = next; break;
            case ContentControl c: c.Content = next; break;
            default: throw new InvalidOperationException("The browser can't be moved.");
        }
        (old as IDisposable)?.Dispose();
    }
}
