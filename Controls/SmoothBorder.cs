using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Boo.Controls;

/// <summary>
/// A Border that leaves no seam between the fill and the border.
/// WPF's Border paints the fill inset inside the border; with rounded corners, the antialiasing of both
/// edges lets the background peek through at the joint (it looks like a grey ring inside a yellow button).
/// Here the fill covers the whole shape and the border is painted on top as a ring, so there's no joint.
/// Meant for uniform thickness and radius, which is what BooSight's templates use.
/// </summary>
public sealed class SmoothBorder : Border
{
    /// <summary>
    /// Thickness the border is painted with, without changing the space it takes (BorderThickness would, and the content
    /// would jump on hover). Unset: BorderThickness. A bright border looks softer when slightly thicker.
    /// </summary>
    public static readonly DependencyProperty StrokeWidthProperty = DependencyProperty.Register(nameof(StrokeWidth), typeof(double), typeof(SmoothBorder),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public double StrokeWidth
    {
        get => (double)GetValue(StrokeWidthProperty);
        set => SetValue(StrokeWidthProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = RenderSize;
        if (size.Width <= 0 || size.Height <= 0) return;

        double t = double.IsNaN(StrokeWidth) ? BorderThickness.Left : StrokeWidth;
        double r = Math.Min(CornerRadius.TopLeft, Math.Min(size.Width, size.Height) / 2);
        var outer = new RectangleGeometry(new Rect(size), r, r);

        if (Background is { } fill)
            dc.DrawGeometry(fill, null, outer);

        if (BorderBrush is { } stroke && t > 0 && size.Width > 2 * t && size.Height > 2 * t)
        {
            // The border, stroked with a pen along the middle of its thickness: on straight edges it lands exactly on a pixel (crisp) and on
            // curves it smooths evenly. (It used to be the difference of two rounded shapes: each with its own antialiasing, and at
            // the corners the border came out in thinner or thicker bits, very visible on the yellow hover border.)
            var pen = new Pen(stroke, t);
            double h = t / 2, cr = Math.Max(0, r - h);
            dc.DrawRoundedRectangle(null, pen, new Rect(h, h, size.Width - t, size.Height - t), cr, cr);
        }
    }
}
