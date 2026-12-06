using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Snowfall.Core;
using WinForms = System.Windows.Forms;

namespace Snowfall;

/// <summary>Notification-area icon with a preset menu, so switching profiles never needs the window.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly App _app;
    private readonly WinForms.NotifyIcon _icon;
    private readonly Icon _image;

    public TrayIcon(App app)
    {
        _app = app;
        _image = MakeIcon();
        _icon = new WinForms.NotifyIcon
        {
            Icon = _image,
            Text = "Snowfall",
            Visible = true,
            ContextMenuStrip = new WinForms.ContextMenuStrip(),
        };
        _icon.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        _icon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) _app.ShowMainWindow(); };
        BuildMenu();
    }

    private void BuildMenu()
    {
        var main = _app.Vm;
        var menu = _icon.ContextMenuStrip!;
        menu.Items.Clear();
        if (main != null)
        {
            var head = new WinForms.ToolStripMenuItem($"CPU {main.CpuTemp}  ·  GPU {main.GpuTemp}") { Enabled = false };
            menu.Items.Add(head);
            menu.Items.Add(new WinForms.ToolStripSeparator());
            foreach (var name in Presets.BuiltIn.Concat(main.UserPresets.Select(p => p.Name)))
            {
                var item = new WinForms.ToolStripMenuItem(name) { Checked = main.ActivePreset == name };
                var n = name;
                item.Click += (_, _) => _app.Dispatcher.BeginInvoke(() => main.ApplyPreset(n));
                menu.Items.Add(item);
                if (name == Presets.BuiltIn[^1] && main.UserPresets.Count > 0) menu.Items.Add(new WinForms.ToolStripSeparator());
            }
            menu.Items.Add(new WinForms.ToolStripSeparator());
        }
        menu.Items.Add("Show Snowfall", null, (_, _) => _app.Dispatcher.BeginInvoke(_app.ShowMainWindow));
        menu.Items.Add("Quit Snowfall", null, (_, _) => _app.Dispatcher.BeginInvoke(_app.Quit));
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

    /// <summary>The app logo at the tray's size; falls back to a drawn orb if the resource can't be read.</summary>
    private static Icon MakeIcon()
    {
        try
        {
            using var s = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Snowfall.ico")).Stream;
            return new Icon(s, WinForms.SystemInformation.SmallIconSize);
        }
        catch (Exception ex) { App.Log("Tray icon", ex); }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var orb = new LinearGradientBrush(new Rectangle(0, 0, 32, 32), Color.FromArgb(0x7F, 0xC4, 0xFF), Color.FromArgb(0x10, 0x5C, 0xD0), 90f);
            g.FillEllipse(orb, 1, 1, 30, 30);
            using var edge = new Pen(Color.FromArgb(0x0B, 0x45, 0xA0), 1.2f);
            g.DrawEllipse(edge, 1, 1, 30, 30);
            using var pen = new Pen(Color.White, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var thin = new Pen(Color.White, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            for (int i = 0; i < 6; i++)
            {
                var a = i * Math.PI / 3;
                float cx = 16, cy = 16, r = 10.5f;
                var (x, y) = ((float)(cx + r * Math.Cos(a)), (float)(cy + r * Math.Sin(a)));
                g.DrawLine(pen, cx, cy, x, y);
                var (mx, my) = ((float)(cx + 6.5 * Math.Cos(a)), (float)(cy + 6.5 * Math.Sin(a)));
                foreach (var side in new[] { -1, 1 })
                {
                    var b = a + side * Math.PI / 4;
                    g.DrawLine(thin, mx, my, (float)(mx + 3.5 * Math.Cos(b)), (float)(my + 3.5 * Math.Sin(b)));
                }
            }
            using var shine = new LinearGradientBrush(new Rectangle(4, 2, 24, 14), Color.FromArgb(150, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f);
            g.FillEllipse(shine, 5, 2, 22, 13);
        }
        var h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _image.Dispose();
    }
}
