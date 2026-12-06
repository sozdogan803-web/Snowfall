using System.Collections;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Snowfall.Controls;

/// <summary>Visible when the value is truthy (true, non-null, non-empty string/collection, non-zero). ConverterParameter "invert" flips it.</summary>
public sealed class VisibleIf : IValueConverter
{
    public static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        int i => i != 0,
        double d => d != 0 && !double.IsNaN(d),
        ICollection c => c.Count > 0,
        _ => true,
    };

    public object Convert(object? value, Type t, object? p, CultureInfo c) =>
        Truthy(value) ^ (p as string == "invert") ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>value == parameter (string compare). Used for preset segments and enum-ish radio groups.</summary>
public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => string.Equals(value?.ToString(), p?.ToString(), StringComparison.OrdinalIgnoreCase);
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => value is true ? p! : Binding.DoNothing;
}

public sealed class MultiEquals : IMultiValueConverter
{
    public object Convert(object?[] values, Type t, object? p, CultureInfo c) =>
        values.Length == 2 && string.Equals(values[0]?.ToString(), values[1]?.ToString(), StringComparison.OrdinalIgnoreCase);
    public object[] ConvertBack(object? value, Type[] t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class Not : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => !VisibleIf.Truthy(value);
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => value is bool b ? !b : Binding.DoNothing;
}

/// <summary>"#RRGGBB" → SolidColorBrush.</summary>
public sealed class HexBrush : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(value as string ?? "#000000")); }
        catch { return Brushes.Black; }
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Temperature (°C) → traffic-light brush for gauges and rows.</summary>
public sealed class TempBrush : IValueConverter
{
    public static readonly SolidColorBrush Cool = Freeze(Color.FromRgb(0x2F, 0x9E, 0x44));
    public static readonly SolidColorBrush Warm = Freeze(Color.FromRgb(0xE0, 0x8A, 0x00));
    public static readonly SolidColorBrush Hot = Freeze(Color.FromRgb(0xD8, 0x2E, 0x22));
    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        double v = value switch { double d => d, float f => f, _ => double.NaN };
        return double.IsNaN(v) ? Brushes.Gray : v >= 85 ? Hot : v >= 70 ? Warm : Cool;
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>0..100 → 0..(parameter or 1) for widths/angles.</summary>
public sealed class Fraction : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        double v = value switch { double d => d, float f => f, int i => i, _ => 0 };
        double max = p is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : 100;
        return Math.Clamp(v / max, 0, 1);
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Noise rating (0..10) → label from NoiseScale.</summary>
public sealed class NoiseLabel : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => value is int i ? Core.NoiseScale.Describe(i) : "";
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>bool → green / red status-light colour.</summary>
public sealed class StatusColor : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) =>
        value is true ? Color.FromRgb(0x34, 0xC7, 0x59) : Color.FromRgb(0xFF, 0x3B, 0x30);
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Attached helpers.</summary>
public static class Ui
{
    // A circular-arc gauge geometry for the overview dials: Ui.Arc = fraction 0..1
    public static Geometry ArcGeometry(double fraction, double size, double thickness)
    {
        fraction = Math.Clamp(fraction, 0, 0.9999);
        const double start = 135, sweep = 270;
        double r = (size - thickness) / 2, cx = size / 2, cy = size / 2;
        Point P(double deg) => new(cx + r * Math.Cos(deg * Math.PI / 180), cy + r * Math.Sin(deg * Math.PI / 180));
        var end = start + sweep * fraction;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(P(start), false, false);
            ctx.ArcTo(P(end), new Size(r, r), 0, sweep * fraction > 180, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    /// <summary>Corner radius for segmented-control pieces (first/middle/last).</summary>
    public static readonly DependencyProperty CornerProperty = DependencyProperty.RegisterAttached(
        "Corner", typeof(CornerRadius), typeof(Ui), new PropertyMetadata(new CornerRadius(0)));
    public static CornerRadius GetCorner(DependencyObject o) => (CornerRadius)o.GetValue(CornerProperty);
    public static void SetCorner(DependencyObject o, CornerRadius v) => o.SetValue(CornerProperty, v);

    /// <summary>Marks a toolbar segment as the selected one.</summary>
    public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.RegisterAttached(
        "IsSelected", typeof(bool), typeof(Ui), new PropertyMetadata(false));
    public static bool GetIsSelected(DependencyObject o) => (bool)o.GetValue(IsSelectedProperty);
    public static void SetIsSelected(DependencyObject o, bool v) => o.SetValue(IsSelectedProperty, v);

    /// <summary>Enter in a TextBox runs this command (Shift+Enter inserts a newline).</summary>
    public static readonly DependencyProperty EnterCommandProperty = DependencyProperty.RegisterAttached(
        "EnterCommand", typeof(ICommand), typeof(Ui), new PropertyMetadata(null, OnEnterCommand));
    public static ICommand? GetEnterCommand(DependencyObject o) => (ICommand?)o.GetValue(EnterCommandProperty);
    public static void SetEnterCommand(DependencyObject o, ICommand? v) => o.SetValue(EnterCommandProperty, v);

    private static void OnEnterCommand(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox tb) return;
        tb.PreviewKeyDown -= EnterDown;
        if (e.NewValue != null) tb.PreviewKeyDown += EnterDown;
    }

    private static void EnterDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        var tb = (TextBox)sender;
        tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        var cmd = GetEnterCommand(tb);
        if (cmd?.CanExecute(null) == true) cmd.Execute(null);
        e.Handled = true;
    }

    /// <summary>Keeps an ItemsControl inside a ScrollViewer scrolled to the bottom when items are added.</summary>
    public static readonly DependencyProperty AutoScrollProperty = DependencyProperty.RegisterAttached(
        "AutoScroll", typeof(bool), typeof(Ui), new PropertyMetadata(false, OnAutoScroll));
    public static bool GetAutoScroll(DependencyObject o) => (bool)o.GetValue(AutoScrollProperty);
    public static void SetAutoScroll(DependencyObject o, bool v) => o.SetValue(AutoScrollProperty, v);

    private static void OnAutoScroll(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv || e.NewValue is not true) return;
        sv.ScrollChanged += (_, a) =>
        {
            if (a.ExtentHeightChange > 0) sv.ScrollToEnd();
        };
    }
}

/// <summary>Draws a 270° gauge arc for a 0..100 value.</summary>
public sealed class GaugeArc : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(GaugeArc),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(GaugeArc),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(nameof(Brush), typeof(Brush), typeof(GaugeArc),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public Brush Brush { get => (Brush)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    private static readonly Pen Track = Draw.Pen(Draw.Frozen(new SolidColorBrush(Color.FromRgb(0xD9, 0xDD, 0xE3))), 9);

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 20) return;
        dc.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        var track = new Pen(Track.Brush, 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawGeometry(null, track, Ui.ArcGeometry(0.9999, size, 9));
        var f = Maximum > 0 ? Value / Maximum : 0;
        if (f > 0.005)
            dc.DrawGeometry(null, new Pen(Brush, 9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, Ui.ArcGeometry(f, size, 9));
        dc.Pop();
    }
}
