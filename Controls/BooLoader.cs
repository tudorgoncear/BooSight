using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Boo.Controls;

/// <summary>Wait without a percentage. The operation's text stays next to the indicator.</summary>
public sealed class BooLoader : Decorator
{
    public static readonly DependencyProperty IsBusyProperty = DependencyProperty.Register(
        nameof(IsBusy), typeof(bool), typeof(BooLoader),
        new PropertyMetadata(false, (d, _) => ((BooLoader)d).Refresh()));

    public bool IsBusy
    {
        get => (bool)GetValue(IsBusyProperty);
        set => SetValue(IsBusyProperty, value);
    }

    private readonly DispatcherTimer _delay = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };

    public BooLoader()
    {
        Visibility = Visibility.Collapsed;
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(0, 0, 8, 0);
        _delay.Tick += (_, _) =>
        {
            _delay.Stop();
            if (!IsLoaded || !IsBusy) return;
            if (Child is null)
            {
                _row.Children.Add(new GhostView { Width = 24, Height = 26, Mood = GhostMood.Thinking });
                for (int i = 0; i < 3; i++)
                {
                    var dot = new Ellipse { Width = 4, Height = 4, Margin = new Thickness(3, 0, 0, 0) };
                    dot.SetResourceReference(Shape.FillProperty, "AccentText");
                    _row.Children.Add(dot);
                }
                Child = _row;
            }
            Visibility = Visibility.Visible;
        };
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => { _delay.Stop(); Visibility = Visibility.Collapsed; };
        IsVisibleChanged += (_, _) => Animate();
    }

    private void Refresh()
    {
        _delay.Stop();
        if (IsLoaded && IsBusy) _delay.Start();
        else Visibility = Visibility.Collapsed;
    }

    private void Animate()
    {
        int i = 0;
        foreach (var dot in _row.Children.OfType<Ellipse>())
        {
            dot.BeginAnimation(OpacityProperty, null);
            if (!IsVisible || GhostView.ReduceMotion) continue;
            dot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, .25, TimeSpan.FromMilliseconds(400))
            {
                BeginTime = TimeSpan.FromMilliseconds(80 * i++),
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
        }
    }
}
