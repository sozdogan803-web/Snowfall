using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Snowfall.Controls;

public sealed record ChartSeries(string Name, Color Color, List<Point> Points);

internal static class Draw
{
    public static readonly Typeface Face = new(new FontFamily("Lucida Grande, Lucida Sans Unicode, Segoe UI"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static FormattedText Text(Visual v, string s, double size, Brush brush) =>
        new(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, brush, VisualTreeHelper.GetDpi(v).PixelsPerDip);

    public static Brush Frozen(Brush b) { b.Freeze(); return b; }
    public static Pen Pen(Brush b, double w, DashStyle? dash = null) { var p = new Pen(b, w) { DashStyle = dash ?? DashStyles.Solid }; p.Freeze(); return p; }

    public static readonly Brush Grid = Frozen(new SolidColorBrush(Color.FromArgb(0x22, 0, 0, 0)));
    public static readonly Brush Axis = Frozen(new SolidColorBrush(Color.FromRgb(0x6E, 0x6E, 0x73)));
    public static readonly Brush Plot = Frozen(new LinearGradientBrush(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xF2, 0xF4, 0xF7), 90));
    public static readonly Pen Border = Pen(Frozen(new SolidColorBrush(Color.FromRgb(0xA5, 0xA5, 0xA5))), 1);
}

/// <summary>A tiny RPM history line for fan cards.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(nameof(Values), typeof(IReadOnlyList<double>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(Sparkline),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x2F, 0x7C, 0xE8)), FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Values { get => (IReadOnlyList<double>?)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        var v = Values;
        double w = ActualWidth, h = ActualHeight;
        if (v == null || v.Count < 2 || w < 4 || h < 4) return;
        double max = Math.Max(v.Max() * 1.1, 100), min = 0;
        var geo = new StreamGeometry();
        var fill = new StreamGeometry();
        const int slots = 90;
        double dx = w / (slots - 1), x0 = w - (v.Count - 1) * dx;
        Point P(int i) => new(x0 + i * dx, h - 1 - (v[i] - min) / (max - min) * (h - 3));
        using (var g = geo.Open())
        {
            g.BeginFigure(P(0), false, false);
            for (int i = 1; i < v.Count; i++) g.LineTo(P(i), true, true);
        }
        using (var g = fill.Open())
        {
            g.BeginFigure(new Point(x0, h), true, true);
            for (int i = 0; i < v.Count; i++) g.LineTo(P(i), false, true);
            g.LineTo(new Point(w, h), false, false);
        }
        var c = (Stroke as SolidColorBrush)?.Color ?? Colors.SteelBlue;
        dc.DrawGeometry(new LinearGradientBrush(Color.FromArgb(0x55, c.R, c.G, c.B), Color.FromArgb(0x05, c.R, c.G, c.B), 90), null, fill);
        dc.DrawGeometry(null, new Pen(Stroke, 1.5) { LineJoin = PenLineJoin.Round }, geo);
    }
}

/// <summary>Simple line chart with axes and a legend, used for lab results.</summary>
public sealed class XYChart : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(nameof(Series), typeof(IReadOnlyList<ChartSeries>), typeof(XYChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty XLabelProperty = DependencyProperty.Register(nameof(XLabel), typeof(string), typeof(XYChart),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty YLabelProperty = DependencyProperty.Register(nameof(YLabel), typeof(string), typeof(XYChart),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty YMinProperty = DependencyProperty.Register(nameof(YMin), typeof(double), typeof(XYChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty YMaxProperty = DependencyProperty.Register(nameof(YMax), typeof(double), typeof(XYChart),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<ChartSeries>? Series { get => (IReadOnlyList<ChartSeries>?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    public string XLabel { get => (string)GetValue(XLabelProperty); set => SetValue(XLabelProperty, value); }
    public string YLabel { get => (string)GetValue(YLabelProperty); set => SetValue(YLabelProperty, value); }
    public double YMin { get => (double)GetValue(YMinProperty); set => SetValue(YMinProperty, value); }
    public double YMax { get => (double)GetValue(YMaxProperty); set => SetValue(YMaxProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 80 || h < 60) return;
        var rect = new Rect(40, 22, w - 52, h - 52);
        dc.DrawRectangle(Draw.Plot, Draw.Border, rect);

        var series = Series ?? Array.Empty<ChartSeries>();
        var all = series.SelectMany(s => s.Points).ToList();
        double xMin = 0, xMax = 100;
        double yMin = !double.IsNaN(YMin) ? YMin : all.Count > 0 ? Math.Floor(all.Min(p => p.Y) / 10) * 10 - 5 : 0;
        double yMax = !double.IsNaN(YMax) ? YMax : all.Count > 0 ? Math.Ceiling(all.Max(p => p.Y) / 10) * 10 + 5 : 100;
        if (yMax - yMin < 1) yMax = yMin + 1;

        Point Map(Point p) => new(rect.Left + (p.X - xMin) / (xMax - xMin) * rect.Width, rect.Bottom - (p.Y - yMin) / (yMax - yMin) * rect.Height);

        var gridPen = Draw.Pen(Draw.Grid, 1);
        for (int i = 0; i <= 5; i++)
        {
            var x = xMin + i * (xMax - xMin) / 5;
            var px = Map(new Point(x, yMin)).X;
            dc.DrawLine(gridPen, new Point(px, rect.Top), new Point(px, rect.Bottom));
            var t = Draw.Text(this, $"{x:0}", 10, Draw.Axis);
            dc.DrawText(t, new Point(px - t.Width / 2, rect.Bottom + 3));
        }
        double yStep = NiceStep((yMax - yMin) / 5);
        for (var y = Math.Ceiling(yMin / yStep) * yStep; y <= yMax + 1e-6; y += yStep)
        {
            var py = Map(new Point(xMin, y)).Y;
            dc.DrawLine(gridPen, new Point(rect.Left, py), new Point(rect.Right, py));
            var t = Draw.Text(this, $"{y:0.#}", 10, Draw.Axis);
            dc.DrawText(t, new Point(rect.Left - t.Width - 5, py - t.Height / 2));
        }
        var xl = Draw.Text(this, XLabel, 10.5, Draw.Axis);
        dc.DrawText(xl, new Point(rect.Left + rect.Width / 2 - xl.Width / 2, rect.Bottom + 16));
        var yl = Draw.Text(this, YLabel, 10.5, Draw.Axis);
        dc.DrawText(yl, new Point(rect.Left - 34, 4));

        if (all.Count == 0)
        {
            var t = Draw.Text(this, "No data yet", 12, Draw.Axis);
            dc.DrawText(t, new Point(rect.Left + rect.Width / 2 - t.Width / 2, rect.Top + rect.Height / 2 - t.Height / 2));
            return;
        }

        dc.PushClip(new RectangleGeometry(new Rect(rect.Left - 5, rect.Top - 5, rect.Width + 10, rect.Height + 10)));
        foreach (var s in series)
        {
            if (s.Points.Count == 0) continue;
            var brush = Draw.Frozen(new SolidColorBrush(s.Color));
            var pen = new Pen(brush, 2) { LineJoin = PenLineJoin.Round };
            var geo = new StreamGeometry();
            using (var g = geo.Open())
            {
                g.BeginFigure(Map(s.Points[0]), false, false);
                foreach (var p in s.Points.Skip(1)) g.LineTo(Map(p), true, true);
            }
            dc.DrawGeometry(null, pen, geo);
            foreach (var p in s.Points) dc.DrawEllipse(Brushes.White, new Pen(brush, 2), Map(p), 3.5, 3.5);
        }
        dc.Pop();

        // legend (top right, inside the header row)
        double lx = rect.Right;
        foreach (var s in series.Reverse())
        {
            var t = Draw.Text(this, s.Name, 10.5, Draw.Axis);
            lx -= t.Width + 22;
            dc.DrawRoundedRectangle(new SolidColorBrush(s.Color), null, new Rect(lx, 7, 12, 8), 2, 2);
            dc.DrawText(t, new Point(lx + 15, 4));
        }
    }

    private static double NiceStep(double raw)
    {
        if (raw <= 0) return 1;
        var mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var n = raw / mag;
        return (n < 1.5 ? 1 : n < 3 ? 2 : n < 7 ? 5 : 10) * mag;
    }
}
