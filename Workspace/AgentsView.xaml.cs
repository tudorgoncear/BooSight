using System.Collections.Specialized;
using System.Windows.Controls;
using System.Windows.Media;

namespace Boo.Workspace;

/// <summary>«Agents» tab: each agent's card and the communication thread, which scrolls by itself while you're at the end.</summary>
public partial class AgentsView : UserControl
{
    public AgentsView(AgentMonitor monitor)
    {
        InitializeComponent();
        DataContext = monitor;
        monitor.Feed.CollectionChanged += OnFeedChanged;
    }

    private void OnFeedChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || FeedList.Items.Count == 0) return;
        // Only if you were viewing the latest: if you scrolled up to read something, it doesn't move you.
        var sv = FindScroll(FeedList);
        if (sv is null || sv.VerticalOffset >= sv.ScrollableHeight - 40)
            Dispatcher.BeginInvoke(() => FeedList.ScrollIntoView(FeedList.Items[^1]), System.Windows.Threading.DispatcherPriority.Background);
    }

    private static ScrollViewer? FindScroll(System.Windows.DependencyObject d)
    {
        if (d is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindScroll(VisualTreeHelper.GetChild(d, i)) is { } found) return found;
        return null;
    }
}
