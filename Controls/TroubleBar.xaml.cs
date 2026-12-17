using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using Boo.Services;

namespace Boo.Controls;

/// <summary>A window's notice bar: <see cref="Troubles.Active"/>. With no problems it takes no space.</summary>
public partial class TroubleBar : UserControl
{
    public TroubleBar()
    {
        InitializeComponent();
        Update();
        NotifyCollectionChangedEventHandler changed = (_, e) =>
        {
            Update();
            // A new notice is announced aloud (a Border with LiveSetting doesn't announce it: it has no automation peer).
            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems?[0] is Trouble t)
                try
                {
                    var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(this);
                    peer?.RaiseNotificationEvent(System.Windows.Automation.AutomationNotificationKind.Other,
                        System.Windows.Automation.AutomationNotificationProcessing.ImportantMostRecent, t.Message, "boosight.aviso");
                }
                catch { }
        };
        Loaded += (_, _) => { Troubles.Active.CollectionChanged += changed; Update(); };
        Unloaded += (_, _) => Troubles.Active.CollectionChanged -= changed;
    }

    private void Update() => Visibility = Troubles.Active.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
}
