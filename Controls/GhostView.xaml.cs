using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Boo.Controls;

/// <summary>States of the BooSight ghost. Each one matches something real happening in the app.</summary>
public enum GhostMood
{
    /// <summary>Idle: floats slowly and blinks now and then.</summary>
    Idle,
    /// <summary>The MCP server is listening: like Idle, with a smile.</summary>
    Listening,
    /// <summary>An explanation just arrived: short hop, happy eyes, cheeks. One-off moment.</summary>
    Excited,
    /// <summary>An AI is working: looks side to side and sways.</summary>
    Thinking,
    /// <summary>The server is stopped: eyes closed and "z".</summary>
    Sleeping,
    /// <summary>Empty state: looks towards the text beside it, waiting.</summary>
    Empty,
}

/// <summary>
/// The BooSight ghost drawn as vectors. Only animates RenderTransform and Opacity.
/// With Windows animations off or in high contrast it stays still in its state's pose.
/// </summary>
public partial class GhostView : UserControl
{
    public static readonly DependencyProperty MoodProperty = DependencyProperty.Register(
        nameof(Mood), typeof(GhostMood), typeof(GhostView),
        new PropertyMetadata(GhostMood.Idle, (d, e) => ((GhostView)d).ApplyMood((GhostMood)e.OldValue)));

    public GhostMood Mood
    {
        get => (GhostMood)GetValue(MoodProperty);
        set => SetValue(MoodProperty, value);
    }

    /// <summary>Pose only, no animation (thumbnails: a single animated ghost per window).</summary>
    public static readonly DependencyProperty IsStaticProperty = DependencyProperty.Register(
        nameof(IsStatic), typeof(bool), typeof(GhostView), new PropertyMetadata(false));

    public bool IsStatic
    {
        get => (bool)GetValue(IsStaticProperty);
        set => SetValue(IsStaticProperty, value);
    }

    /// <summary>Reduced motion: what Windows asks for (client-area animations off or high contrast).</summary>
    public static bool ReduceMotion => !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast;

    private static readonly IEasingFunction EaseOut = Freeze(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction EaseInOut = Freeze(new SineEase { EasingMode = EasingMode.EaseInOut });
    private static readonly Random Rng = new();

    private readonly DispatcherTimer _blinkTimer = new(DispatcherPriority.Background);
    private bool _running;

    public GhostView()
    {
        InitializeComponent();
        _blinkTimer.Tick += (_, _) => { BlinkOnce(); ScheduleBlink(); };
        Loaded += (_, _) => { _running = true; ApplyMood(Mood); };
        Unloaded += (_, _) => { _running = false; StopAll(); };
        IsVisibleChanged += (_, _) =>
        {
            // Nothing moves in a hidden or minimised window.
            _running = IsVisible && IsLoaded;
            if (_running) ApplyMood(Mood); else StopAll();
        };
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    private bool HasOpenEyes(GhostMood m) => m is GhostMood.Idle or GhostMood.Listening or GhostMood.Thinking or GhostMood.Empty;

    private void ApplyMood(GhostMood previous)
    {
        var m = Mood;

        // Cara
        OpenEyes.Visibility = HasOpenEyes(m) ? Visibility.Visible : Visibility.Collapsed;
        SleepEyes.Visibility = m == GhostMood.Sleeping ? Visibility.Visible : Visibility.Collapsed;
        HappyEyes.Visibility = m == GhostMood.Excited ? Visibility.Visible : Visibility.Collapsed;
        Smile.Visibility = m is GhostMood.Listening or GhostMood.Empty ? Visibility.Visible : Visibility.Collapsed;
        OMouth.Visibility = m == GhostMood.Thinking ? Visibility.Visible : Visibility.Collapsed;
        OpenMouth.Visibility = m == GhostMood.Excited ? Visibility.Visible : Visibility.Collapsed;
        Z1.Visibility = Z2.Visibility = m == GhostMood.Sleeping ? Visibility.Visible : Visibility.Collapsed;
        Silhouette.Opacity = m == GhostMood.Sleeping ? 0.82 : 1;

        // Static pose for each state (the only thing seen with reduced motion)
        StopAll();
        Look.X = m == GhostMood.Empty ? 1.8 : 0;
        Look.Y = m == GhostMood.Empty ? 1.2 : 0;
        CheekL.Opacity = CheekR.Opacity = m == GhostMood.Excited ? 0.75 : 0;
        Sway.Angle = m == GhostMood.Sleeping ? -6 : 0;

        if (!_running || ReduceMotion || IsStatic) return;

        switch (m)
        {
            case GhostMood.Idle or GhostMood.Listening:
                // Still: it's in view the whole session. It only blinks and, now and then, floats once.
                ScheduleBlink();
                break;
            case GhostMood.Empty:
                Float(3.0, 2.6);
                ScheduleBlink();
                break;
            case GhostMood.Thinking:
                Float(2.0, 2.2);
                SwayLoop();
                LookAround();
                ScheduleBlink();
                break;
            case GhostMood.Sleeping:
                Breathe();
                Snore();
                break;
            case GhostMood.Excited:
                Jump();
                break;
        }
    }

    private void StopAll()
    {
        _blinkTimer.Stop();
        foreach (var (target, prop) in new (Animatable, DependencyProperty)[]
                 {
                     (Bob, TranslateTransform.YProperty), (Sway, RotateTransform.AngleProperty),
                     (Squash, ScaleTransform.ScaleXProperty), (Squash, ScaleTransform.ScaleYProperty),
                     (ShadowScale, ScaleTransform.ScaleXProperty), (ShadowScale, ScaleTransform.ScaleYProperty),
                     (Look, TranslateTransform.XProperty), (Look, TranslateTransform.YProperty),
                     (Blink, ScaleTransform.ScaleYProperty),
                     (Z1Move, TranslateTransform.YProperty), (Z2Move, TranslateTransform.YProperty),
                 })
            target.BeginAnimation(prop, null);
        Z1.BeginAnimation(OpacityProperty, null);
        Z2.BeginAnimation(OpacityProperty, null);
        Bob.Y = 0;
        Squash.ScaleX = Squash.ScaleY = 1;
        ShadowScale.ScaleX = ShadowScale.ScaleY = 1;
        Blink.ScaleY = 1;
        Z1.Opacity = Z2.Opacity = 1;
    }

    private static AnimationTimeline Loop(double from, double to, double seconds, IEasingFunction ease)
    {
        var a = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease,
        };
        Timeline.SetDesiredFrameRate(a, 30); // slow movement: 30 fps is plenty and saves CPU
        return a;
    }

    /// <summary>Floats up and down; the floor shadow shrinks as it rises.</summary>
    private void Float(double px, double seconds)
    {
        Bob.BeginAnimation(TranslateTransform.YProperty, Loop(0, -px, seconds, EaseInOut));
        ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, Loop(1, 0.82, seconds, EaseInOut));
    }

    private void SwayLoop()
    {
        var a = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        a.KeyFrames.Add(new EasingDoubleKeyFrame(-4, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.2)), EaseInOut));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(4, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.6)), EaseInOut));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4.8)), EaseInOut));
        Timeline.SetDesiredFrameRate(a, 30);
        Sway.BeginAnimation(RotateTransform.AngleProperty, a);
    }

    /// <summary>Looks one way, the other and up, with pauses, like someone thinking.</summary>
    private void LookAround()
    {
        var x = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        var y = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        void K(double t, double vx, double vy)
        {
            x.KeyFrames.Add(new EasingDoubleKeyFrame(vx, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(t)), EaseOut));
            y.KeyFrames.Add(new EasingDoubleKeyFrame(vy, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(t)), EaseOut));
        }
        K(0.0, 0, 0); K(0.35, -2.4, 0); K(1.4, -2.4, 0); K(1.75, 2.4, 0); K(2.8, 2.4, 0);
        K(3.15, 0.6, -2.2); K(4.2, 0.6, -2.2); K(4.5, 0, 0); K(5.2, 0, 0);
        Look.BeginAnimation(TranslateTransform.XProperty, x);
        Look.BeginAnimation(TranslateTransform.YProperty, y);
    }

    private void Breathe()
    {
        Squash.BeginAnimation(ScaleTransform.ScaleYProperty, Loop(1, 0.975, 2.4, EaseInOut));
        Squash.BeginAnimation(ScaleTransform.ScaleXProperty, Loop(1, 1.015, 2.4, EaseInOut));
    }

    private void Snore()
    {
        void Z(UIElement el, TranslateTransform t, double delay)
        {
            var o = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = TimeSpan.FromSeconds(delay) };
            o.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            o.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.6))));
            o.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.4))));
            var m = new DoubleAnimation(2, -4, TimeSpan.FromSeconds(2.4)) { RepeatBehavior = RepeatBehavior.Forever, BeginTime = o.BeginTime };
            Timeline.SetDesiredFrameRate(o, 30);
            Timeline.SetDesiredFrameRate(m, 30);
            el.BeginAnimation(OpacityProperty, o);
            t.BeginAnimation(TranslateTransform.YProperty, m);
        }
        Z(Z1, Z1Move, 0);
        Z(Z2, Z2Move, 0.8);
    }

    /// <summary>Short hop with a squash on landing: ~0.55 s, once.</summary>
    private void Jump()
    {
        var up = TimeSpan.FromMilliseconds(170);
        var land = TimeSpan.FromMilliseconds(380);
        var settle = TimeSpan.FromMilliseconds(560);

        var y = new DoubleAnimationUsingKeyFrames();
        y.KeyFrames.Add(new EasingDoubleKeyFrame(-11, KeyTime.FromTimeSpan(up), EaseOut));
        y.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(land), new QuadraticEase { EasingMode = EasingMode.EaseIn }));
        Bob.BeginAnimation(TranslateTransform.YProperty, y);

        var sy = new DoubleAnimationUsingKeyFrames();
        sy.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromTimeSpan(up), EaseOut));
        sy.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(land - TimeSpan.FromMilliseconds(40))));
        sy.KeyFrames.Add(new EasingDoubleKeyFrame(0.9, KeyTime.FromTimeSpan(land + TimeSpan.FromMilliseconds(40)), EaseOut));
        sy.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(settle), EaseOut));
        Squash.BeginAnimation(ScaleTransform.ScaleYProperty, sy);

        var sx = new DoubleAnimationUsingKeyFrames();
        sx.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(up), EaseOut));
        sx.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(land - TimeSpan.FromMilliseconds(40))));
        sx.KeyFrames.Add(new EasingDoubleKeyFrame(1.08, KeyTime.FromTimeSpan(land + TimeSpan.FromMilliseconds(40)), EaseOut));
        sx.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(settle), EaseOut));
        Squash.BeginAnimation(ScaleTransform.ScaleXProperty, sx);

        var sh = new DoubleAnimationUsingKeyFrames();
        sh.KeyFrames.Add(new EasingDoubleKeyFrame(0.6, KeyTime.FromTimeSpan(up), EaseOut));
        sh.KeyFrames.Add(new EasingDoubleKeyFrame(1.1, KeyTime.FromTimeSpan(land)));
        sh.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(settle), EaseOut));
        ShadowScale.BeginAnimation(ScaleTransform.ScaleXProperty, sh);
    }

    private void ScheduleBlink()
    {
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(Rng.Next(3200, 6500));
        _blinkTimer.Start();
    }

    private void BlinkOnce()
    {
        _blinkTimer.Stop();
        if (!_running || !HasOpenEyes(Mood)) return;
        var a = new DoubleAnimationUsingKeyFrames();
        a.KeyFrames.Add(new EasingDoubleKeyFrame(0.08, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70)), EaseOut));
        a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(170)), EaseOut));
        Blink.BeginAnimation(ScaleTransform.ScaleYProperty, a);

        // At rest, one in three times it rises 3 px and comes back (≈2.4 s, gentle). A sign of life, not constant motion.
        if (Mood is GhostMood.Idle or GhostMood.Listening && Rng.Next(3) == 0)
        {
            var bob = new DoubleAnimation(0, -3, TimeSpan.FromSeconds(1.2)) { AutoReverse = true, EasingFunction = EaseInOut };
            Timeline.SetDesiredFrameRate(bob, 30);
            Bob.BeginAnimation(TranslateTransform.YProperty, bob);
        }
    }
}
