using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Snowfall.Controls;

/// <summary>
/// Paintable picture of one ARGB zone: a row of fan rings (LEDs around each ring) or a plain strip.
/// Click or drag over LEDs to paint them; Ctrl-click paints a whole fan. Paint requests go to
/// <see cref="PaintCommand"/> with the LED indices (IEnumerable&lt;int&gt;).
/// </summary>
public sealed class LedZoneEditor : FrameworkElement
{
    public static readonly DependencyProperty LedsProperty = DependencyProperty.Register(nameof(Leds), typeof(IReadOnlyList<string>), typeof(LedZoneEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty LedsPerFanProperty = DependencyProperty.Register(nameof(LedsPerFan), typeof(int), typeof(LedZoneEditor),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty PaintCommandProperty = DependencyProperty.Register(nameof(PaintCommand), typeof(ICommand), typeof(LedZoneEditor));

    public IReadOnlyList<string>? Leds { get => (IReadOnlyList<string>?)GetValue(LedsProperty); set => SetValue(LedsProperty, value); }
    public int LedsPerFan { get => (int)GetValue(LedsPerFanProperty); set => SetValue(LedsPerFanProperty, value); }
    public ICommand? PaintCommand { get => (ICommand?)GetValue(PaintCommandProperty); set => SetValue(PaintCommandProperty, value); }

    private const double FanSize = 104, FanGap = 14, LedRadius = 5.5, StripCell = 17;

    private static readonly Brush FanBody = Draw.Frozen(new RadialGradientBrush(Color.FromRgb(0x2C, 0x2C, 0x30), Color.FromRgb(0x16, 0x16, 0x18)));
    private static readonly Pen FanRim = Draw.Pen(Draw.Frozen(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3E))), 1.5);
    private static readonly Brush Hub = Draw.Frozen(new SolidColorBrush(Color.FromRgb(0x0E, 0x0E, 0x10)));
    private static readonly Pen Blade = Draw.Pen(Draw.Frozen(new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x2A))), 7);
    private static readonly Pen LedEdge = Draw.Pen(Draw.Frozen(new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0))), 1);
    private static readonly Brush Label = Draw.Frozen(new SolidColorBrush(Color.FromRgb(0x8E, 0x8E, 0x93)));

    private readonly Dictionary<string, (Brush Fill, Brush Glow)> _brushes = new();
    private Point[] _pos = Array.Empty<Point>();
    private int[] _fanOf = Array.Empty<int>();
    private readonly HashSet<int> _stroke = new();

    private int Count => Leds?.Count ?? 0;

    /// <summary>Lays out LED centres for a given width; returns the height needed.</summary>
    private double Layout(double width)
    {
        int n = Count, per = LedsPerFan;
        _pos = new Point[n];
        _fanOf = new int[n];
        if (n == 0) return 0;
        if (double.IsInfinity(width) || width <= 0) width = 600;

        if (per <= 0)
        {
            int cols = Math.Max(1, (int)((width - 4) / StripCell));
            for (int i = 0; i < n; i++)
            {
                _pos[i] = new Point(2 + StripCell / 2 + i % cols * StripCell, 2 + StripCell / 2 + i / cols * StripCell);
                _fanOf[i] = 0;
            }
            return 4 + Math.Ceiling(n / (double)cols) * StripCell;
        }

        int fans = (n + per - 1) / per;
        int perRow = Math.Max(1, (int)((width + FanGap) / (FanSize + FanGap)));
        double rowH = FanSize + 18;
        double r = FanSize / 2 - 9;
        for (int i = 0; i < n; i++)
        {
            int f = i / per, k = i % per;
            double cx = f % perRow * (FanSize + FanGap) + FanSize / 2;
            double cy = f / perRow * rowH + FanSize / 2;
            double a = (-90 + k * 360.0 / per) * Math.PI / 180;
            _pos[i] = new Point(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
            _fanOf[i] = f;
        }
        return Math.Ceiling(fans / (double)perRow) * rowH;
    }

    protected override Size MeasureOverride(Size available)
    {
        var h = Layout(available.Width);
        return new Size(double.IsInfinity(available.Width) ? 600 : available.Width, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width);
        return finalSize;
    }

    private (Brush Fill, Brush Glow) BrushesFor(string hex)
    {
        if (_brushes.TryGetValue(hex, out var b)) return b;
        var c = Rgb.Rgb.Parse(hex);
        var color = Color.FromRgb(c.R, c.G, c.B);
        var fill = Draw.Frozen(new RadialGradientBrush(Color.FromRgb((byte)(c.R / 2 + 127), (byte)(c.G / 2 + 127), (byte)(c.B / 2 + 127)), color)
        { GradientOrigin = new Point(0.35, 0.3) });
        var glow = Draw.Frozen(new RadialGradientBrush(Color.FromArgb(0x90, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B)));
        if (_brushes.Count > 256) _brushes.Clear();
        return _brushes[hex] = (fill, glow);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // hit-testable background
        var leds = Leds;
        if (leds == null || leds.Count == 0) return;
        if (_pos.Length != leds.Count) Layout(ActualWidth);

        int per = LedsPerFan;
        if (per > 0)
        {
            int fans = (leds.Count + per - 1) / per;
            for (int f = 0; f < fans; f++)
            {
                var c = FanCentre(f);
                dc.DrawEllipse(FanBody, FanRim, c, FanSize / 2, FanSize / 2);
                for (int k = 0; k < 7; k++)
                {
                    double a = k * Math.PI * 2 / 7;
                    dc.DrawLine(Blade, new Point(c.X + 14 * Math.Cos(a), c.Y + 14 * Math.Sin(a)),
                        new Point(c.X + 32 * Math.Cos(a + 0.5), c.Y + 32 * Math.Sin(a + 0.5)));
                }
                dc.DrawEllipse(Hub, FanRim, c, 13, 13);
                var label = Draw.Text(this, $"Fan {f + 1}", 9.5, Label);
                dc.DrawText(label, new Point(c.X - label.Width / 2, c.Y + FanSize / 2 + 2));
            }
        }

        for (int i = 0; i < leds.Count; i++)
        {
            var (fill, glow) = BrushesFor(leds[i]);
            dc.DrawEllipse(glow, null, _pos[i], LedRadius * 2.3, LedRadius * 2.3);
            dc.DrawEllipse(fill, LedEdge, _pos[i], LedRadius, LedRadius);
        }
    }

    private Point FanCentre(int f)
    {
        int perRow = Math.Max(1, (int)((ActualWidth + FanGap) / (FanSize + FanGap)));
        return new Point(f % perRow * (FanSize + FanGap) + FanSize / 2, f / perRow * (FanSize + 18) + FanSize / 2);
    }

    private int HitTest(Point p)
    {
        int best = -1;
        double bestD = (LedRadius + 5) * (LedRadius + 5);
        for (int i = 0; i < _pos.Length; i++)
        {
            var d = (_pos[i] - p).LengthSquared;
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    private void PaintAt(Point p, bool wholeFan)
    {
        int i = HitTest(p);
        if (i < 0) return;
        IEnumerable<int> targets = wholeFan && LedsPerFan > 0
            ? Enumerable.Range(0, _pos.Length).Where(j => _fanOf[j] == _fanOf[i])
            : new[] { i };
        var fresh = targets.Where(_stroke.Add).ToArray();
        if (fresh.Length > 0 && PaintCommand?.CanExecute(fresh) == true) PaintCommand.Execute(fresh);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _stroke.Clear();
        CaptureMouse();
        PaintAt(e.GetPosition(this), Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = HitTest(e.GetPosition(this)) >= 0 ? Cursors.Hand : null;
        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
            PaintAt(e.GetPosition(this), Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
        _stroke.Clear();
    }
}
