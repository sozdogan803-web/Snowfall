using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Snowfall.Core;

namespace Snowfall.Controls;

/// <summary>
/// Interactive temperature → duty curve. Drag points, double-click empty space to add one,
/// right-click a point to remove it. The edited curve is written back on mouse-up.
/// </summary>
public sealed class CurveEditor : FrameworkElement
{
    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points), typeof(List<CurvePoint>), typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
            (d, _) => ((CurveEditor)d).OnPointsChanged()));
    public static readonly DependencyProperty CurrentTempProperty = DependencyProperty.Register(nameof(CurrentTemp), typeof(double), typeof(CurveEditor),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CurrentPercentProperty = DependencyProperty.Register(nameof(CurrentPercent), typeof(double), typeof(CurveEditor),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MinPercentProperty = DependencyProperty.Register(nameof(MinPercent), typeof(double), typeof(CurveEditor),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public List<CurvePoint>? Points { get => (List<CurvePoint>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public double CurrentTemp { get => (double)GetValue(CurrentTempProperty); set => SetValue(CurrentTempProperty, value); }
    public double CurrentPercent { get => (double)GetValue(CurrentPercentProperty); set => SetValue(CurrentPercentProperty, value); }
    /// <summary>Lowest allowed duty (pumps use 40).</summary>
    public double MinPercent { get => (double)GetValue(MinPercentProperty); set => SetValue(MinPercentProperty, value); }

    private const double TMin = 20, TMax = 100;
    private List<CurvePoint> _work = new();
    private int _drag = -1, _hover = -1;
    private bool _dirty;

    public CurveEditor()
    {
        Focusable = true;
        Cursor = Cursors.Arrow;
        ClipToBounds = true;
    }

    private void OnPointsChanged()
    {
        if (_drag >= 0) return;
        _work = (Points ?? new()).Select(p => new CurvePoint(p.T, p.P)).ToList();
        InvalidateVisual();
    }

    private Rect Plot => new(42, 12, Math.Max(10, ActualWidth - 56), Math.Max(10, ActualHeight - 42));

    private Point ToScreen(double t, double p)
    {
        var r = Plot;
        return new Point(r.Left + (t - TMin) / (TMax - TMin) * r.Width, r.Bottom - p / 100 * r.Height);
    }

    private (double t, double p) FromScreen(Point s)
    {
        var r = Plot;
        var t = TMin + (s.X - r.Left) / r.Width * (TMax - TMin);
        var p = (r.Bottom - s.Y) / r.Height * 100;
        return (Math.Round(Math.Clamp(t, TMin, TMax)), Math.Round(Math.Clamp(p, MinPercent, 100)));
    }

    private int HitTest(Point s)
    {
        for (int i = _work.Count - 1; i >= 0; i--)
            if ((ToScreen(_work[i].T, _work[i].P) - s).Length <= 9) return i;
        return -1;
    }

    // ---------------------------------------------------------------- input

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var pos = e.GetPosition(this);
        if (e.ClickCount == 2 && HitTest(pos) < 0)
        {
            if (_work.Count >= 8) return;
            var (t, p) = FromScreen(pos);
            _work.Add(new CurvePoint(t, p));
            _work = _work.OrderBy(x => x.T).ToList();
            Commit();
            e.Handled = true;
            return;
        }
        _drag = HitTest(pos);
        if (_drag >= 0)
        {
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (_drag >= 0 && e.LeftButton == MouseButtonState.Pressed)
        {
            var (t, p) = FromScreen(pos);
            // keep x-order: a point can't cross its neighbours
            double lo = _drag > 0 ? _work[_drag - 1].T + 1 : TMin;
            double hi = _drag < _work.Count - 1 ? _work[_drag + 1].T - 1 : TMax;
            _work[_drag] = new CurvePoint(Math.Clamp(t, lo, hi), p);
            _dirty = true;
            InvalidateVisual();
            return;
        }
        var h = HitTest(pos);
        if (h != _hover) { _hover = h; Cursor = h >= 0 ? Cursors.Hand : Cursors.Arrow; InvalidateVisual(); }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag < 0) return;
        ReleaseMouseCapture();
        _drag = -1;
        if (_dirty) Commit();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var i = HitTest(e.GetPosition(this));
        if (i >= 0 && _work.Count > 2)
        {
            _work.RemoveAt(i);
            Commit();
            e.Handled = true;
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hover != -1) { _hover = -1; InvalidateVisual(); }
    }

    private void Commit()
    {
        _dirty = false;
        Points = _work.Select(p => new CurvePoint(p.T, p.P)).ToList();
        InvalidateVisual();
    }

    // ---------------------------------------------------------------- rendering

    private static readonly Brush Fill = Draw.Frozen(new LinearGradientBrush(Color.FromArgb(0x50, 0x3A, 0x8E, 0xF0), Color.FromArgb(0x08, 0x3A, 0x8E, 0xF0), 90));
    private static readonly Pen Line = Draw.Pen(Draw.Frozen(new SolidColorBrush(Color.FromRgb(0x1D, 0x6F, 0xE0))), 2.2);
    private static readonly Pen Marker = Draw.Pen(Draw.Frozen(new SolidColorBrush(Color.FromRgb(0xE2, 0x3B, 0x2E))), 1.2, DashStyles.Dash);
    private static readonly Brush Hot = Draw.Frozen(new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0x3B, 0x30)));
    private static readonly Pen KnobEdge = Draw.Pen(Draw.Frozen(new SolidColorBrush(Color.FromRgb(0x1A, 0x55, 0xB0))), 1);

    protected override void OnRender(DrawingContext dc)
    {
        var r = Plot;
        dc.DrawRectangle(Draw.Plot, Draw.Border, r);

        // 89 °C+ zone: the 7800X3D's throttle point
        var hot = ToScreen(89, 0).X;
        dc.DrawRectangle(Hot, null, new Rect(hot, r.Top, r.Right - hot, r.Height));

        var grid = Draw.Pen(Draw.Grid, 1);
        for (double t = TMin; t <= TMax; t += 10)
        {
            var x = ToScreen(t, 0).X;
            dc.DrawLine(grid, new Point(x, r.Top), new Point(x, r.Bottom));
            var ft = Draw.Text(this, $"{t:0}°", 10, Draw.Axis);
            dc.DrawText(ft, new Point(x - ft.Width / 2, r.Bottom + 4));
        }
        for (double p = 0; p <= 100; p += 20)
        {
            var y = ToScreen(TMin, p).Y;
            dc.DrawLine(grid, new Point(r.Left, y), new Point(r.Right, y));
            var ft = Draw.Text(this, $"{p:0}%", 10, Draw.Axis);
            dc.DrawText(ft, new Point(r.Left - ft.Width - 5, y - ft.Height / 2));
        }

        if (_work.Count >= 2)
        {
            var pts = new List<Point> { ToScreen(TMin, _work[0].P) };
            pts.AddRange(_work.Select(p => ToScreen(p.T, p.P)));
            pts.Add(ToScreen(TMax, _work[^1].P));

            var fill = new StreamGeometry();
            using (var g = fill.Open())
            {
                g.BeginFigure(new Point(pts[0].X, r.Bottom), true, true);
                foreach (var p in pts) g.LineTo(p, false, true);
                g.LineTo(new Point(pts[^1].X, r.Bottom), false, false);
            }
            dc.DrawGeometry(Fill, null, fill);

            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(pts[0], false, false);
                foreach (var p in pts.Skip(1)) g.LineTo(p, true, true);
            }
            dc.DrawGeometry(null, Line, line);
        }

        // live temperature marker
        if (!double.IsNaN(CurrentTemp) && CurrentTemp >= TMin && CurrentTemp <= TMax)
        {
            var x = ToScreen(CurrentTemp, 0).X;
            dc.DrawLine(Marker, new Point(x, r.Top), new Point(x, r.Bottom));
            if (_work.Count >= 2)
            {
                var y = ToScreen(CurrentTemp, Curve.Eval(_work, CurrentTemp)).Y;
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xE2, 0x3B, 0x2E)), new Pen(Brushes.White, 1.5), new Point(x, y), 4.5, 4.5);
            }
            var label = Draw.Text(this, $"{CurrentTemp:0} °C", 10, new SolidColorBrush(Color.FromRgb(0xC0, 0x2A, 0x20)));
            dc.DrawText(label, new Point(Math.Min(x + 4, r.Right - label.Width - 2), r.Top + 3));
        }

        // glossy Aqua knobs
        for (int i = 0; i < _work.Count; i++)
        {
            var c = ToScreen(_work[i].T, _work[i].P);
            var rad = i == _drag ? 8 : i == _hover ? 7.5 : 6.5;
            var body = new RadialGradientBrush(Color.FromRgb(0x9C, 0xD0, 0xFF), Color.FromRgb(0x1F, 0x6B, 0xD8))
            { GradientOrigin = new Point(0.5, 0.85), Center = new Point(0.5, 0.7), RadiusX = 0.8, RadiusY = 0.8 };
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)), null, new Point(c.X, c.Y + 1.2), rad, rad);
            dc.DrawEllipse(body, KnobEdge, c, rad, rad);
            var shine = new LinearGradientBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 90);
            dc.DrawEllipse(shine, null, new Point(c.X, c.Y - rad * 0.38), rad * 0.68, rad * 0.45);

            if (i == _drag || i == _hover)
            {
                var tip = Draw.Text(this, $"{_work[i].T:0}° → {_work[i].P:0}%", 10.5, Brushes.White);
                var box = new Rect(c.X - tip.Width / 2 - 6, c.Y - rad - tip.Height - 10, tip.Width + 12, tip.Height + 4);
                if (box.Top < 0) box.Y = c.Y + rad + 6;
                box.X = Math.Clamp(box.X, 0, Math.Max(0, ActualWidth - box.Width));
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xD8, 0x20, 0x20, 0x20)), null, box, 4, 4);
                dc.DrawText(tip, new Point(box.X + 6, box.Y + 2));
            }
        }
    }
}
