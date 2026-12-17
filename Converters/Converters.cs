using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Boo.Models;

namespace Boo.Converters;

/// <summary>Visible if the value "has something": not null, non-empty string, number ≠ 0, non-empty collection, bool true.</summary>
public sealed class NotEmptyToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool has = value switch
        {
            null => false,
            string s => !string.IsNullOrWhiteSpace(s),
            int i => i != 0,
            bool b => b,
            ICollection c => c.Count > 0,
            _ => true,
        };
        return has ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// Category colour (or layer colour if IsLayer=true).
/// ConverterParameter="bg" returns the translucent colour for backgrounds.
/// Returns shared brushes from <see cref="Themes.ThemeManager"/> that change colour with the theme (live).
/// </summary>
public sealed class CategoryBrushConverter : IValueConverter
{
    public bool IsLayer { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Themes.ThemeManager.DataBrush(IsLayer, value as string, parameter as string == "bg");

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class CategoryLabelConverter : IValueConverter
{
    public bool IsLayer { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (IsLayer ? Layers.Get(value as string) : Categories.Get(value as string)).Label;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// Image path → thumbnail. Loaded fully into memory (OnLoad) so the file isn't left locked, and decoded
/// at the width given in the parameter (320 px by default) so big screenshots don't waste memory.
/// </summary>
public sealed class ThumbnailConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || !System.IO.File.Exists(path)) return null;
        try
        {
            var img = new System.Windows.Media.Imaging.BitmapImage();
            img.BeginInit();
            img.UriSource = new Uri(path);
            img.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            img.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
            img.DecodePixelWidth = int.TryParse(parameter as string, out var w) ? w : 320;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch (Exception) { return null; } // damaged image or unsupported format
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NotConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

public sealed class BoolToBrushConverter : IValueConverter
{
    public Brush TrueBrush { get; set; } = Brushes.LimeGreen;
    public Brush FalseBrush { get; set; } = Brushes.IndianRed;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? TrueBrush : FalseBrush;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Two or more? (to show a number on a dot only when there are several).</summary>
public sealed class ManyConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is int n && n >= 2;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Width of a small bar: percentage (0–100) × total width ÷ 100. Values: [percentage, width].</summary>
public sealed class FractionConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        double pct = values.Length > 0 && values[0] is IConvertible p ? System.Convert.ToDouble(p, CultureInfo.InvariantCulture) : 0;
        double total = values.Length > 1 && values[1] is IConvertible t ? System.Convert.ToDouble(t, CultureInfo.InvariantCulture) : 0;
        // At least a little visible if something has been spent.
        return pct <= 0 ? 0.0 : Math.Max(3, Math.Clamp(pct, 0, 100) * total / 100);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Percentage (0–100) → scale (0–1), to fill a bar with ScaleX.</summary>
public sealed class PercentScaleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is IConvertible c ? Math.Clamp(System.Convert.ToDouble(c, CultureInfo.InvariantCulture), 0, 100) / 100 : 0.0;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>«Shop.Web/Components/OrderRow.razor» → «OrderRow.razor».</summary>
public sealed class FileNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string p ? System.IO.Path.GetFileName(p.TrimEnd('/', '\\')) : "";
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>«Shop.Web/Components/OrderRow.razor» → «Shop.Web/Components/» (empty if there's no folder).</summary>
public sealed class FileFolderConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string p) return "";
        int i = p.TrimEnd('/', '\\').LastIndexOfAny(['/', '\\']);
        return i > 0 ? p[..(i + 1)] : "";
    }
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>A date said the way people speak: «now», «5 min ago», «today, 14:52», «yesterday», «Dec 3».</summary>
public sealed class AgoConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset when) return "";
        var t = when.LocalDateTime;
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return Services.Loc.T("now");
        if (d.TotalHours < 1) return Services.Loc.F("{0} min ago", (int)d.TotalMinutes);
        if (t.Date == DateTime.Today) return Services.Loc.F("today, {0:HH:mm}", t);
        if (t.Date == DateTime.Today.AddDays(-1)) return Services.Loc.T("yesterday");
        return t.ToString(t.Year == DateTime.Today.Year ? "d MMM" : "d MMM yyyy", CultureInfo.CurrentUICulture).Replace(".", "");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
