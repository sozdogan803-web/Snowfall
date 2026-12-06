using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Snowfall.Rgb;

/// <summary>
/// Direct driver for MSI 800-series Mystic Light controllers (USB 0DB0:0076, e.g. X870E boards), used instead of
/// OpenRGB because OpenRGB only streams per-LED frames to them, always to all four headers, and the controller
/// takes ~90 ms per header frame. Here only headers in use are streamed, and the controller's own effects
/// (breathing, rainbow wave) are used where they match, which are perfectly smooth.
/// </summary>
/// <remarks>
/// Area settings: HID feature report 0x50, 290 bytes. Row i (0 JARGB 1, 1 JARGB 2, 2 JARGB 3, 3 JAF, 4–17 other headers)
/// starts at 1 + 16·i: mode, colours 1–4 (RGB each), colour count − 1,
/// flags (select all·7 | direction·6 | user colour·5 | brightness 0–5·2 | speed 0–2), cycle.
/// Modes: 0 off, 1 wave, 2 steady, 3 flame, 4 breathing, 5 colour ring, 6 lightning, 7 recreation, 8 meteor, 9 advanced (per-LED frames).
/// Byte 289 saves to the controller's flash; always 0 here. Full write-up: docs/msi-mystic-light-0076.md.
/// Per-LED frame: feature report 0x51, 761 bytes: 0x51, 0x09, header (JAF 08 / JARGB 04), JARGB number − 1, 0, 0, LED count, RGB….
/// In any mode but advanced the controller ignores per-LED frames for that header.
/// </remarks>
internal static class MsiGen1
{
    public const string Name = "MSI MYSTIC LIGHT";
    public const byte Off = 0, Wave = 1, Steady = 2, Flame = 3, Breathe = 4, ColorRing = 5, Lightning = 6, Meteor = 8;
    private const int Length = 290, FrameLength = 761;

    /// <summary>Zones as OpenRGB names them, so per-LED colours and calibration carry over.</summary>
    /// <remarks>shortcut: 40 LEDs per header, OpenRGB's size here; make it configurable when a longer strip shows up.</remarks>
    public static RgbDeviceInfo Device { get; } = new(-1, Name, "Motherboard", 160,
        new[] { "JAF", "JARGB 1", "JARGB 2", "JARGB 3" }.Select((z, i) => new RgbZoneInfo(Name, z, i * 40, 40)).ToList());

    /// <summary>Settings rows in order JARGB 1, JARGB 2, JARGB 3, JAF.</summary>
    public static readonly string[] Rows = ["JARGB 1", "JARGB 2", "JARGB 3", "JAF"];

    /// <summary>Per-LED (advanced) mode on every header, exactly as OpenRGB and SignalRGB set it up.</summary>
    public static byte[] Advanced { get; } = MakeAdvanced();

    private static byte[] MakeAdvanced()
    {
        var b = new byte[Length];
        b[0] = 0x50;
        byte[] row = [9, 0xFF, 0, 0, 0, 0xFF, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 3, 0x15, 0x78];
        for (int i = 0; i < 4; i++) row.CopyTo(b, 1 + 16 * i);
        row.CopyTo(b, 1 + 16 * 17);
        (b[1 + 16 * 17 + 14], b[1 + 16 * 17 + 15]) = (0x95, 0);
        return b;
    }

    /// <summary>The current settings, or null when this controller isn't there.</summary>
    public static byte[]? Read()
    {
        using var h = Open();
        if (h == null) return null;
        var b = new byte[Length];
        b[0] = 0x50;
        return HidD_GetFeature(h, b, Length) ? b : null;
    }

    public static bool Write(byte[] settings)
    {
        using var h = Open();
        if (h == null) return false;
        var b = (byte[])settings.Clone();
        b[Length - 1] = 0;
        return HidD_SetFeature(h, b, Length);
    }

    /// <summary><paramref name="current"/> with the four ARGB headers in <paramref name="mode"/>.</summary>
    /// <param name="colors">One per row (see <see cref="Rows"/>), or null for the controller's rainbow.</param>
    /// <param name="level">Brightness 0–5 (0–100 %).</param>
    /// <param name="speed">0 slow, 1 medium, 2 fast.</param>
    public static byte[] Areas(byte[] current, byte mode, Rgb[]? colors, int level, int speed)
    {
        var b = (byte[])current.Clone();
        for (int i = 0; i < 4; i++)
        {
            int r = 1 + 16 * i;
            b[r] = mode;
            if (colors != null) (b[r + 1], b[r + 2], b[r + 3]) = (colors[i].R, colors[i].G, colors[i].B);
            b[r + 13] = 0;
            b[r + 14] = (byte)((colors != null ? 1 << 5 : 0) | Math.Clamp(level, 0, 5) << 2 | Math.Clamp(speed, 0, 2));
        }
        return b;
    }

    /// <summary>Streams one header's LEDs (advanced mode only). Blocks ~90 ms while the controller takes it.</summary>
    public static bool SendLeds(string zone, ReadOnlySpan<Rgb> leds)
    {
        int n = Math.Min(leds.Length, 240);
        var b = new byte[FrameLength];
        (b[0], b[1], b[6]) = (0x51, 0x09, (byte)n);
        (b[2], b[3]) = zone switch
        {
            "JAF" => ((byte)0x08, (byte)0),
            "JARGB 1" => ((byte)0x04, (byte)0),
            "JARGB 2" => ((byte)0x04, (byte)1),
            "JARGB 3" => ((byte)0x04, (byte)2),
            _ => throw new ArgumentException("Unknown MSI header " + zone),
        };
        for (int i = 0; i < n; i++) (b[7 + 3 * i], b[8 + 3 * i], b[9 + 3 * i]) = (leds[i].R, leds[i].G, leds[i].B);
        using var h = Open();
        return h != null && HidD_SetFeature(h, b, FrameLength);
    }

    private static SafeFileHandle? Open()
    {
        var hid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");
        if (CM_Get_Device_Interface_List_SizeW(out int len, ref hid, null, 0) != 0) return null;
        var list = new char[len];
        if (CM_Get_Device_Interface_ListW(ref hid, null, list, len, 0) != 0) return null;
        var path = new string(list).Split('\0').FirstOrDefault(p => p.Contains("vid_0db0&pid_0076", StringComparison.OrdinalIgnoreCase));
        if (path == null) return null;
        var h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (!h.IsInvalid) return h;
        h.Dispose();
        return null;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_List_SizeW(out int len, ref Guid g, string? id, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern int CM_Get_Device_Interface_ListW(ref Guid g, string? id, char[] buf, int len, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [DllImport("hid.dll")] private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buffer, int length);
    [DllImport("hid.dll")] private static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buffer, int length);
}
