using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Snowfall.Controls;

/// <summary>The Snowfall mark drawn at the element's size (square, centred).</summary>
public sealed class LogoMark : FrameworkElement
{
    protected override void OnRender(DrawingContext dc)
    {
        var s = Math.Min(ActualWidth, ActualHeight);
        if (s <= 0) return;
        dc.PushTransform(new TranslateTransform((ActualWidth - s) / 2, (ActualHeight - s) / 2));
        Logo.Draw(dc, s);
        dc.Pop();
    }
}

/// <summary>
/// The Snowfall logo: an Aqua orb in a brushed bezel ringed by an ARGB light ring, with a white
/// snowflake over faint fan blades. Vector, drawn in a 256-unit box; small sizes drop fine detail.
/// Also writes the multi-size .ico used for the exe, window and tray.
/// </summary>
public static class Logo
{
    private const double C = 128;

    private static Point P(double r, double deg)
    {
        var a = deg * Math.PI / 180;
        return new Point(C + r * Math.Cos(a), C + r * Math.Sin(a));
    }

    private static Color Hex(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    private static Color Hue(double h)
    {
        h = (h % 360 + 360) % 360 / 60;
        double x = 1 - Math.Abs(h % 2 - 1);
        var (r, g, b) = (int)h switch { 0 => (1d, x, 0d), 1 => (x, 1d, 0d), 2 => (0d, 1d, x), 3 => (0d, x, 1d), 4 => (x, 0d, 1d), _ => (1d, 0d, x) };
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    public static void Draw(DrawingContext dc, double size)
    {
        bool full = size >= 48;
        double px = 256 / size; // one device pixel, in logo units
        dc.PushTransform(new ScaleTransform(size / 256, size / 256));

        double bezel = full ? 118 : 126, ringOut = full ? 109 : 117, ringIn = full ? 99 : 104, disc = ringIn;

        // soft shadow under the bezel
        if (full)
        {
            var shadow = new RadialGradientBrush { Center = new Point(0.5, 0.5), GradientOrigin = new Point(0.5, 0.5), RadiusX = 0.5, RadiusY = 0.5 };
            shadow.GradientStops.Add(new GradientStop(Hex(0x55000000), 0.86));
            shadow.GradientStops.Add(new GradientStop(Hex(0x00000000), 1));
            dc.DrawEllipse(shadow, null, new Point(C, C + 5), 127, 125);
        }

        // brushed-metal bezel
        var metal = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        metal.GradientStops.Add(new GradientStop(Hex(0xFFFDFDFE), 0));
        metal.GradientStops.Add(new GradientStop(Hex(0xFFD5D9E0), 0.45));
        metal.GradientStops.Add(new GradientStop(Hex(0xFFA9B0BB), 0.8));
        metal.GradientStops.Add(new GradientStop(Hex(0xFF8A919D), 1));
        dc.DrawEllipse(metal, new Pen(new SolidColorBrush(Hex(0xFF5F6673)), Math.Max(1.4, px)), new Point(C, C), bezel, bezel);

        // ARGB light ring (rainbow, starting blue at the top)
        if (size >= 24)
        {
            const int steps = 120;
            for (int i = 0; i < steps; i++)
            {
                double a0 = -90 + i * 360.0 / steps, a1 = a0 + 360.0 / steps + 0.9;
                dc.DrawGeometry(new SolidColorBrush(Hue(210 + i * 360.0 / steps)), null, RingSegment(ringIn, ringOut, a0, a1));
            }
            // diffuser: light on top, shaded below
            var diff = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            diff.GradientStops.Add(new GradientStop(Hex(0x70FFFFFF), 0));
            diff.GradientStops.Add(new GradientStop(Hex(0x10FFFFFF), 0.45));
            diff.GradientStops.Add(new GradientStop(Hex(0x00000000), 0.6));
            diff.GradientStops.Add(new GradientStop(Hex(0x38000000), 1));
            var ring = new CombinedGeometry(GeometryCombineMode.Exclude, new EllipseGeometry(new Point(C, C), ringOut, ringOut), new EllipseGeometry(new Point(C, C), ringIn, ringIn));
            dc.DrawGeometry(diff, null, ring);
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Hex(0x66000000)), Math.Max(1.2, px)), new Point(C, C), ringOut, ringOut);
        }

        // Aqua orb
        var orb = new RadialGradientBrush { GradientOrigin = new Point(0.5, 0.95), Center = new Point(0.5, 0.75), RadiusX = 0.8, RadiusY = 0.8 };
        orb.GradientStops.Add(new GradientStop(Hex(0xFF7FD3FF), 0));
        orb.GradientStops.Add(new GradientStop(Hex(0xFF2A86EA), 0.5));
        orb.GradientStops.Add(new GradientStop(Hex(0xFF0B3C94), 1));
        dc.DrawEllipse(orb, new Pen(new SolidColorBrush(Hex(0xFF06275F)), Math.Max(1.4, px)), new Point(C, C), disc, disc);

        dc.PushClip(new EllipseGeometry(new Point(C, C), disc, disc));

        // bottom refraction glow
        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(Hex(0x907FE6FF), 0));
        glow.GradientStops.Add(new GradientStop(Hex(0x007FE6FF), 1));
        dc.DrawEllipse(glow, null, new Point(C, C + disc * 0.78), disc * 0.8, disc * 0.42);

        // faint swept fan blades behind the flake
        if (full)
        {
            var blade = new SolidColorBrush(Hex(0x26FFFFFF));
            for (int k = 0; k < 7; k++)
            {
                double a = k * 360.0 / 7 - 70;
                var g = new StreamGeometry();
                using (var c = g.Open())
                {
                    c.BeginFigure(P(18, a), true, true);
                    c.BezierTo(P(50, a - 8), P(82, a + 6), P(disc - 4, a + 30), true, true);
                    c.BezierTo(P(80, a + 44), P(46, a + 40), P(18, a + 34), true, true);
                }
                dc.DrawGeometry(blade, null, g);
            }
        }

        // snowflake
        double arm = full ? 70 : 80;
        var flake = Flake(arm, full);
        double w = full ? 12 : Math.Max(20, px * 1.7);
        var shadowPen = new Pen(new SolidColorBrush(Hex(0x5A031A4A)), w + (full ? 3 : 0)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        dc.PushTransform(new TranslateTransform(0, full ? 4 : px));
        dc.DrawGeometry(null, shadowPen, flake);
        dc.Pop();
        var snow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        snow.GradientStops.Add(new GradientStop(Colors.White, 0.35));
        snow.GradientStops.Add(new GradientStop(Hex(0xFFD6E9FF), 1));
        dc.DrawGeometry(null, new Pen(snow, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, flake);

        // hub
        if (full)
        {
            var hub = new RadialGradientBrush { GradientOrigin = new Point(0.4, 0.3) };
            hub.GradientStops.Add(new GradientStop(Colors.White, 0));
            hub.GradientStops.Add(new GradientStop(Hex(0xFFBFD9F7), 1));
            dc.DrawEllipse(hub, new Pen(new SolidColorBrush(Hex(0xFF7FA3D0)), 1.5), new Point(C, C), 15, 15);
        }

        // gloss
        var gloss = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        gloss.GradientStops.Add(new GradientStop(Hex(0xC8FFFFFF), 0));
        gloss.GradientStops.Add(new GradientStop(Hex(0x14FFFFFF), 1));
        dc.DrawEllipse(gloss, null, new Point(C, C - disc * 0.47), disc * 0.8, disc * 0.5);

        dc.Pop(); // clip
        dc.Pop(); // scale
    }

    private static Geometry RingSegment(double r0, double r1, double a0, double a1)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(P(r1, a0), true, true);
            c.ArcTo(P(r1, a1), new Size(r1, r1), 0, false, SweepDirection.Clockwise, true, false);
            c.LineTo(P(r0, a1), true, false);
            c.ArcTo(P(r0, a0), new Size(r0, r0), 0, false, SweepDirection.Counterclockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    private static Geometry Flake(double arm, bool full)
    {
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            void Line(Point a, Point b) { c.BeginFigure(a, false, false); c.LineTo(b, true, true); }
            void Branch(double at, double len, double a)
            {
                var root = P(at, a);
                foreach (var side in new[] { -1, 1 })
                {
                    var t = (a + side * 48) * Math.PI / 180;
                    Line(root, new Point(root.X + len * Math.Cos(t), root.Y + len * Math.Sin(t)));
                }
            }
            for (int k = 0; k < 6; k++)
            {
                double a = -90 + k * 60;
                Line(new Point(C, C), P(arm, a));
                if (full) { Branch(arm * 0.5, 24, a); Branch(arm * 0.78, 14, a); }
                else Branch(arm * 0.55, 26, a);
            }
        }
        g.Freeze();
        return g;
    }

    public static BitmapSource Render(int size)
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen()) Draw(dc, size);
        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        bmp.Freeze();
        return bmp;
    }

    public static void SavePng(string path, int size)
    {
        using var fs = File.Create(path);
        var e = new PngBitmapEncoder();
        e.Frames.Add(BitmapFrame.Create(Render(size)));
        e.Save(fs);
    }

    /// <summary>Writes a Windows .ico with every common size (DIB frames, PNG for 256).</summary>
    public static void WriteIco(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 };
        var images = sizes.Select(s => s >= 256 ? Png(Render(s)) : Dib(Render(s))).ToList();
        using var w = new BinaryWriter(File.Create(path));
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            byte d = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            w.Write(d); w.Write(d); w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(images[i].Length); w.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) w.Write(img);
    }

    private static byte[] Png(BitmapSource b)
    {
        var e = new PngBitmapEncoder();
        e.Frames.Add(BitmapFrame.Create(b));
        using var m = new MemoryStream();
        e.Save(m);
        return m.ToArray();
    }

    private static byte[] Dib(BitmapSource b)
    {
        int n = b.PixelWidth, stride = n * 4, maskStride = (n + 31) / 32 * 4;
        var px = new byte[stride * n];
        new FormatConvertedBitmap(b, PixelFormats.Bgra32, null, 0).CopyPixels(px, stride, 0); // straight alpha
        using var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        w.Write(40); w.Write(n); w.Write(n * 2); w.Write((short)1); w.Write((short)32);
        w.Write(0); w.Write(stride * n + maskStride * n); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (int y = n - 1; y >= 0; y--) w.Write(px, y * stride, stride);
        w.Write(new byte[maskStride * n]);
        w.Flush();
        return m.ToArray();
    }

    /// <summary>Design check: every size on light and dark backgrounds.</summary>
    public static void SavePreview(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 48, 64, 128, 256 };
        int width = sizes.Sum() + 20 * (sizes.Length + 1), height = 2 * (256 + 40);
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Hex(0xFFECECEC)), null, new Rect(0, 0, width, height / 2));
            dc.DrawRectangle(new SolidColorBrush(Hex(0xFF1F1F1F)), null, new Rect(0, height / 2, width, height / 2));
            for (int row = 0; row < 2; row++)
            {
                double x = 20;
                foreach (var s in sizes)
                {
                    var img = Render(s);
                    dc.DrawImage(img, new Rect(x, row * height / 2 + 20 + 256 - s, s, s));
                    x += s + 20;
                }
            }
        }
        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(v);
        using var fs = File.Create(path);
        var e = new PngBitmapEncoder();
        e.Frames.Add(BitmapFrame.Create(bmp));
        e.Save(fs);
    }
}
