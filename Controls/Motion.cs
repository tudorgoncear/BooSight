using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Boo.Controls;

/// <summary>
/// BooSight's few entrance animations. Only Opacity and RenderTransform, strong ease-out, &lt; 250 ms.
/// Used for what arrives on its own (an explanation, an AI message), never for what the keyboard does.
/// </summary>
public static class Motion
{
    private static readonly IEasingFunction EaseOut = Freeze(new QuinticEase { EasingMode = EasingMode.EaseOut });

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    /// <summary>Enters from <paramref name="fromY"/> px with a fade. With reduced motion, only the fade.</summary>
    public static void Enter(UIElement el, double fromY = 8, int ms = 220)
    {
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms * 0.8)) { EasingFunction = EaseOut });
        if (GhostView.ReduceMotion) return;
        var move = new TranslateTransform();
        el.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = EaseOut });
    }
}
