using System.Diagnostics;
using OpenRGB.NET;
using Snowfall.Core;

namespace Snowfall.Rgb;

public sealed record RgbDeviceInfo(int Index, string Name, string Type, int LedCount, IReadOnlyList<RgbZoneInfo> Zones);

/// <summary>A run of LEDs within a device, e.g. one ARGB header. <see cref="Start"/> is the device-wide LED index.</summary>
public sealed record RgbZoneInfo(string Device, string Name, int Start, int Count)
{
    public string Key => $"{Device}/{Name}";
}

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Parse(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length != 6) return new Rgb(255, 255, 255);
        return new Rgb(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..], 16));
    }

    public string Hex => $"#{R:X2}{G:X2}{B:X2}";

    public Rgb Scale(double k) => new((byte)Math.Clamp(R * k, 0, 255), (byte)Math.Clamp(G * k, 0, 255), (byte)Math.Clamp(B * k, 0, 255));

    public static Rgb Lerp(Rgb a, Rgb b, double t) => new(
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    public static Rgb FromHsv(double h, double s, double v)
    {
        h = (h % 360 + 360) % 360;
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0d), < 120 => (x, c, 0d), < 180 => (0d, c, x),
            < 240 => (0d, x, c), < 300 => (x, 0d, c), _ => (c, 0d, x),
        };
        return new((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
    }
}

/// <summary>
/// Software lighting effects streamed to OpenRGB's SDK server. With the backend set to None the effects only
/// drive the in-app preview and MSI Mystic Light keeps control of the LEDs.
/// </summary>
public sealed class RgbService : IDisposable
{
    private readonly Func<double?> _cpuTemp;
    private OpenRgbClient? _client;
    private Thread? _thread;
    private volatile bool _stop;
    private readonly object _lock = new();
    private List<RgbDeviceInfo> _devices = new();
    private readonly HashSet<int> _customModeSet = new();
    private DateTime _lastStaticPush;
    private string _lastStaticKey = "";

    public RgbSettings Settings { get; set; }
    public string Status { get; private set; } = "Not connected";
    public bool Connected => _client?.Connected == true || _msiDirect;
    private volatile bool _msiDirect;
    public IReadOnlyList<RgbDeviceInfo> Devices => _devices;

    /// <summary>Preview colours (16 LEDs) for the UI, updated with the effect.</summary>
    public Rgb[] Preview { get; } = new Rgb[16];

    public event Action? Changed;

    public RgbService(RgbSettings settings, Func<double?> cpuTemp)
    {
        Settings = settings;
        _cpuTemp = cpuTemp;
    }

    public void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "Snowfall RGB" };
        _thread.Start();
    }

    private int _connecting;
    private DateTime _lastAttempt;
    private static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(5);

    /// <param name="quiet">Background retry: skips the "Connecting…" flash in the UI.</param>
    public Task ConnectAsync(bool quiet = false) => Task.Run(() =>
    {
        if (Interlocked.Exchange(ref _connecting, 1) == 1) return;
        try { ConnectCore(quiet); }
        finally { _lastAttempt = DateTime.UtcNow; Volatile.Write(ref _connecting, 0); }
    });

    /// <summary>Snapshots: never talk to a real OpenRGB server; <see cref="SeedDemo"/> supplies the devices.</summary>
    public bool Offline { get; set; }

    public void SeedDemo(List<RgbDeviceInfo> devices)
    {
        _devices = devices;
        Status = $"Connected · {devices.Count} device{(devices.Count == 1 ? "" : "s")}";
        Changed?.Invoke();
    }

    private void ConnectCore(bool quiet)
    {
        if (Offline) return;
        if (Settings.Backend != "OpenRGB")
        {
            lock (_lock) Disconnect();
            Status = "Off · MSI Mystic Light keeps control";
            Changed?.Invoke();
            return;
        }
        if (!quiet)
        {
            Status = "Connecting…";
            Changed?.Invoke();
        }
        // An MSI 800-series board is driven directly (see MsiGen1); OpenRGB still drives everything else.
        // Connecting happens outside the lock so a missing OpenRGB doesn't stall the MSI board's frames.
        var msi = MsiGen1.Read() != null;
        var devices = msi ? new List<RgbDeviceInfo> { MsiGen1.Device } : new();
        OpenRgbClient? client = null;
        string status;
        try
        {
            client = new OpenRgbClient(Settings.Host, Settings.Port, "Snowfall", true, 1500);
            devices.AddRange(client.GetAllControllerData().Where(d => !(msi && d.Name == MsiGen1.Name)).Select(ToInfo));
            status = devices.Count == 0
                ? "Connected · OpenRGB found no devices"
                : $"Connected · {devices.Count} device{(devices.Count == 1 ? "" : "s")}";
        }
        catch (Exception ex)
        {
            client?.Dispose();
            client = null;
            var unreachable = ex is System.Net.Sockets.SocketException or TimeoutException;
            status = msi ? "Connected · MSI board (direct)"
                : unreachable ? "OpenRGB SDK server not reachable (start OpenRGB with --server) · retrying"
                : "OpenRGB error: " + ex.Message;
        }
        lock (_lock)
        {
            Disconnect();
            (_client, _devices, _msiDirect) = (client, devices, msi);
            _customModeSet.Clear();
            _lastStaticKey = "";
            _msiKey = "";
            Status = status;
        }
        Changed?.Invoke();
    }

    private static RgbDeviceInfo ToInfo(OpenRGB.NET.Device d)
    {
        var zones = new List<RgbZoneInfo>();
        int start = 0;
        foreach (var z in d.Zones)
        {
            if (z.LedCount > 0) zones.Add(new RgbZoneInfo(d.Name, z.Name, start, (int)z.LedCount));
            start += (int)z.LedCount;
        }
        return new RgbDeviceInfo(d.Index, d.Name, d.Type.ToString(), d.Leds.Length, zones);
    }

    private void Disconnect()
    {
        try { _client?.Dispose(); } catch { }
        _client = null;
        _devices = new();
        _msiDirect = false;
    }

    /// <summary>A solid colour shown instead of the effect (calibration photos, "identify this zone").</summary>
    /// <remarks><see cref="Anim"/> "pulse" animates the colour (Claude Code status signals).</remarks>
    public sealed record TestPattern(Rgb Color, string? Zone, DateTime? Until, string? Anim = null);

    /// <summary>Brightness multiplier for an animated pattern: pulse fades up from dark and back every 10 s.</summary>
    /// <remarks>MSI's controller only takes a few Direct-mode frames per second, so slow fades are the only smooth option.</remarks>
    private static double AnimLevel(string? anim, double age) =>
        anim == "pulse" ? 0.5 - 0.5 * Math.Cos(age * 2 * Math.PI / 10) : 1;

    private volatile TestPattern? _test;
    private DateTime _testSince;
    private double TestAge => (DateTime.UtcNow - _testSince).TotalSeconds;
    private int _revision;

    /// <summary>When set, every LED shows <see cref="TestPattern.Color"/> (or only <see cref="TestPattern.Zone"/>, the rest dark).</summary>
    public TestPattern? Test
    {
        get => _test;
        set { _testSince = DateTime.UtcNow; _test = value; Invalidate(); Changed?.Invoke(); }
    }

    /// <summary>Forces the next static frame out, e.g. after per-LED colours or calibration change.</summary>
    public void Invalidate() => Interlocked.Increment(ref _revision);

    private static bool IsStatic(RgbSettings s, TestPattern? test) =>
        test != null ? test.Anim == null : s.Effect is "Static" or "Off" or "Temperature" or "Per-LED";

    private void Loop()
    {
        var sw = Stopwatch.StartNew();
        while (!_stop)
        {
            var t = sw.Elapsed.TotalSeconds;
            var frameStart = sw.ElapsedMilliseconds;
            var s = Settings;
            // OpenRGB may start after Snowfall, or restart: keep trying in the background.
            if (!Offline && s.Backend == "OpenRGB" && _client == null && Volatile.Read(ref _connecting) == 0
                && DateTime.UtcNow - _lastAttempt > RetryEvery)
                _ = ConnectAsync(quiet: true);
            var test = _test;
            if (test?.Until is { } until && DateTime.UtcNow > until) { Test = null; test = null; }
            SyncHardwareBreathing(s, test);
            try
            {
                RenderPreview(s, t, test);
                Push(s, t, test);
            }
            catch (Exception ex)
            {
                Status = "Lost connection: " + ex.Message;
                lock (_lock) Disconnect();
                Changed?.Invoke();
            }
            // Time spent pushing (an MSI header frame alone takes ~90 ms) counts towards the frame interval.
            var wait = (IsStatic(s, test) ? 100 : 33) - (int)(sw.ElapsedMilliseconds - frameStart);
            if (wait > 0) Thread.Sleep(wait);
        }
    }

    private byte[]? _hwSaved;
    private TestPattern? _hwShown;

    /// <summary>A pulse on every LED (Claude signals) runs on the MSI controller's own breathing effect when there is one,
    /// because streamed frames step. The streamed pulse keeps going underneath, so other boards still get it.</summary>
    /// <remarks>shortcut: if Snowfall dies mid-breath the fans keep breathing until OpenRGB restarts or the PC reboots;
    /// restore on startup if that ever bites.</remarks>
    private void SyncHardwareBreathing(RgbSettings s, TestPattern? test)
    {
        var want = test is { Anim: "pulse", Zone: null } && s.Backend == "OpenRGB" && Connected ? test : null;
        if (ReferenceEquals(want, _hwShown)) return;
        _hwShown = want;
        try
        {
            if (want == null)
            {
                if (_hwSaved != null) MsiGen1.Write(_hwSaved);
                _hwSaved = null;
                return;
            }
            _hwSaved ??= MsiGen1.Read();
            if (_hwSaved == null) return;
            var colors = MsiGen1.Rows.Select(z => HwColor(s, want.Color.Scale(Math.Clamp(s.Brightness / 100.0, 0, 1)), z)).ToArray();
            MsiGen1.Write(MsiGen1.Areas(_hwSaved, MsiGen1.Breathe, colors, 5, 0));
        }
        catch { } // a hardware hiccup must not take down the effect loop; the streamed pulse still shows
    }

    private Rgb HwColor(RgbSettings s, Rgb c, string zoneName)
    {
        var key = _devices.SelectMany(d => d.Zones).FirstOrDefault(z => z.Name == zoneName)?.Key;
        ColorCalibration? cal = null;
        if (key == null || !s.Calibration.TryGetValue(key, out cal)) s.Calibration.TryGetValue("*", out cal);
        return cal == null || cal.IsIdentity ? c : Calibrate(cal, c);
    }

    private void RenderPreview(RgbSettings s, double t, TestPattern? test)
    {
        var bright = Math.Clamp(s.Brightness / 100.0, 0, 1);
        if (test != null)
        {
            Array.Fill(Preview, test.Color.Scale(bright * AnimLevel(test.Anim, TestAge)));
            return;
        }
        if (s.Effect != "Per-LED")
        {
            Render(s, t, Preview, 0);
            return;
        }
        // Per-LED: show the first zone that has colours painted.
        var fallback = Rgb.Parse(s.Color);
        var zone = _devices.SelectMany(d => d.Zones).FirstOrDefault(z => s.LedColors.ContainsKey(z.Key));
        List<string>? list = null;
        if (zone != null) s.LedColors.TryGetValue(zone.Key, out list);
        else list = s.LedColors.Values.FirstOrDefault();
        for (int i = 0; i < Preview.Length; i++)
        {
            Rgb c = fallback;
            if (list is { Count: > 0 }) c = Rgb.Parse(list[i * list.Count / Preview.Length]);
            Preview[i] = c.Scale(bright);
        }
    }

    /// <summary>The device-wide frame, before calibration.</summary>
    private void RenderDevice(RgbSettings s, double t, TestPattern? test, RgbDeviceInfo d, Rgb[] frame)
    {
        var bright = Math.Clamp(s.Brightness / 100.0, 0, 1);
        if (test != null)
        {
            var on = test.Color.Scale(bright * AnimLevel(test.Anim, TestAge));
            if (test.Zone == null) { Array.Fill(frame, on); return; }
            Array.Fill(frame, default);
            foreach (var z in d.Zones.Where(z => z.Key == test.Zone || z.Name == test.Zone))
                for (int j = 0; j < z.Count && z.Start + j < frame.Length; j++) frame[z.Start + j] = on;
            return;
        }
        if (s.Effect == "Per-LED")
        {
            var fallback = Rgb.Parse(s.Color);
            Array.Fill(frame, fallback.Scale(bright));
            foreach (var z in d.Zones)
            {
                if (!s.LedColors.TryGetValue(z.Key, out var list)) continue;
                for (int j = 0; j < z.Count && z.Start + j < frame.Length; j++)
                    frame[z.Start + j] = (j < list.Count ? Rgb.Parse(list[j]) : fallback).Scale(bright);
            }
            return;
        }
        Render(s, t, frame, 0);
    }

    /// <summary>out = 255 · gain · (in / 255)^gamma, per channel.</summary>
    public static Rgb Calibrate(ColorCalibration c, Rgb v)
    {
        static byte Ch(byte x, double gain, double gamma) =>
            (byte)Math.Round(Math.Clamp(255 * gain * Math.Pow(x / 255.0, gamma), 0, 255));
        return new(Ch(v.R, c.Red, c.Gamma), Ch(v.G, c.Green, c.Gamma), Ch(v.B, c.Blue, c.Gamma));
    }

    private static void Calibrate(RgbSettings s, RgbDeviceInfo d, Rgb[] frame)
    {
        var cal = s.Calibration;
        if (cal.Count == 0) return;
        cal.TryGetValue("*", out var all);
        foreach (var z in d.Zones)
        {
            var c = cal.TryGetValue(z.Key, out var own) ? own : all;
            if (c == null || c.IsIdentity) continue;
            for (int j = 0; j < z.Count && z.Start + j < frame.Length; j++)
                frame[z.Start + j] = Calibrate(c, frame[z.Start + j]);
        }
    }

    private static readonly Rgb Cold = new(40, 120, 255), Warm = new(40, 230, 120), Hot = new(255, 60, 30);

    /// <summary>Fills <paramref name="leds"/> with the current frame of the effect.</summary>
    private void Render(RgbSettings s, double t, Rgb[] leds, int offset)
    {
        var c1 = Rgb.Parse(s.Color);
        var c2 = Rgb.Parse(s.Color2);
        var bright = Math.Clamp(s.Brightness / 100.0, 0, 1);
        var speed = 0.1 + s.Speed / 100.0 * 1.9; // cycles per ~second-ish
        int n = leds.Length;
        for (int i = 0; i < n; i++)
        {
            Rgb c = s.Effect switch
            {
                "Off" => new Rgb(0, 0, 0),
                "Breathing" => c1.Scale(0.08 + 0.92 * (0.5 - 0.5 * Math.Cos(t * speed * Math.PI))),
                "Spectrum" => Rgb.FromHsv(t * speed * 60, 1, 1),
                "Wave" or "Colour ring" => Rgb.FromHsv(t * speed * 90 + (i + offset) * 360.0 / Math.Max(n, 12), 1, 1),
                "Gradient" => Rgb.Lerp(c1, c2, 0.5 + 0.5 * Math.Sin(t * speed * 1.5 + (i + offset) * 0.45)),
                "Temperature" => TempColor(_cpuTemp()),
                // Approximations of the MSI chip's own effects, for the preview and for non-MSI devices.
                "Rainbow breathing" => Rgb.FromHsv(t * speed * 20, 1, 1).Scale(0.08 + 0.92 * (0.5 - 0.5 * Math.Cos(t * speed * Math.PI))),
                "Flame" => c1.Scale(0.45 + 0.55 * Hash(Math.Floor(t * 8 * speed) * 31 + i)),
                "Meteor" => c1.Scale(MeteorLevel(t * speed, i, n)),
                "Rainbow meteor" => Rgb.FromHsv(t * speed * 40 + i * 8, 1, 1).Scale(MeteorLevel(t * speed, i, n)),
                "Lightning" => Hash(Math.Floor(t * speed * 4)) > 0.8 ? c1 : default,
                "Rainbow lightning" => Hash(Math.Floor(t * speed * 4)) > 0.8 ? Rgb.FromHsv(Hash(Math.Floor(t * speed * 4) + 0.5) * 360, 1, 1) : default,
                // Streamed effects: slow or flickery by nature, so they still look right at an MSI header's ~10 frames a second.
                "Aurora" => Rgb.FromHsv(165 + 70 * Math.Sin(t * speed * 0.4 + (i + offset) * 0.21) + 25 * Math.Sin(t * speed * 0.23 - (i + offset) * 0.09),
                    0.85, 0.55 + 0.45 * Math.Sin(t * speed * 0.31 + (i + offset) * 0.15 + 1)),
                "Candle" => Rgb.Lerp(new Rgb(255, 70, 0), new Rgb(255, 150, 20), Hash(Math.Floor(t * (4 + speed * 4)) * 7 + i))
                    .Scale(0.55 + 0.45 * Hash(Math.Floor(t * (4 + speed * 4)) * 13 + i * 3)),
                "Twinkle" => c1.Scale(Math.Max(0.12, TwinkleLevel(t * speed * 0.5 + Hash(i * 17.31)))),
                "Police" => PoliceColor(t * speed, i),
                _ => c1,
            };
            leds[i] = c.Scale(bright);
        }
    }

    /// <summary>A meteor's head travelling along the strip with a 6-LED tail: 1 at the head, fading to 0.</summary>
    private static double MeteorLevel(double phase, int i, int n) => Math.Max(0, 1 - ((phase * n * 0.5 - i) % n + n) % n / 6);

    /// <summary>One sparkle per cycle: full at the start of the cycle, faded out after 15% of it.</summary>
    private static double TwinkleLevel(double phase)
    {
        var p = phase - Math.Floor(phase);
        return p < 0.15 ? 1 - p / 0.15 : 0;
    }

    /// <summary>Blocks of 4 LEDs alternate red and blue: red flashes twice, then blue twice.</summary>
    private static Rgb PoliceColor(double phase, int i)
    {
        int slot = (int)Math.Floor(phase * 8) % 8;
        return i / 4 % 2 == 0
            ? slot is 0 or 2 ? new Rgb(255, 0, 0) : default
            : slot is 4 or 6 ? new Rgb(0, 40, 255) : default;
    }

    /// <summary>Repeatable pseudo-random 0..1 for a number.</summary>
    private static double Hash(double x)
    {
        var v = Math.Sin(x * 12.9898) * 43758.5453;
        return v - Math.Floor(v);
    }

    private static Rgb TempColor(double? temp)
    {
        var x = temp ?? 40;
        return x < 55 ? Rgb.Lerp(Cold, Warm, Math.Clamp((x - 35) / 20, 0, 1))
                      : Rgb.Lerp(Warm, Hot, Math.Clamp((x - 55) / 25, 0, 1));
    }

    private void Push(RgbSettings s, double t, TestPattern? test)
    {
        var client = _client;
        var openRgb = client is { Connected: true };
        if (!openRgb && !_msiDirect) return;
        var key =$"{s.Effect}|{s.Color}|{s.Brightness}|{string.Join(",", s.DisabledDevices)}|" +
                  $"{(s.Effect == "Temperature" ? Math.Round(_cpuTemp() ?? 0) : 0)}|{test}|{Volatile.Read(ref _revision)}";
        if (IsStatic(s, test) && key == _lastStaticKey && (DateTime.UtcNow - _lastStaticPush).TotalSeconds < 3) return;

        lock (_lock)
        {
            foreach (var d in _devices)
            {
                if (s.DisabledDevices.Contains(d.Name) || d.LedCount == 0) continue;
                if (d == MsiGen1.Device)
                {
                    PushMsi(s, t, test, d);
                    continue;
                }
                if (!openRgb) continue;
                if (_customModeSet.Add(d.Index)) client!.SetCustomMode(d.Index);
                var frame = new Rgb[d.LedCount];
                RenderDevice(s, t, test, d, frame);
                Calibrate(s, d, frame);
                var colors = frame.Select(c => new Color(c.R, c.G, c.B)).ToArray();
                client!.UpdateLeds(d.Index, colors);
            }
        }
        _lastStaticKey = key;
        _lastStaticPush = DateTime.UtcNow;
    }

    private string _msiKey = "";
    private DateTime _msiKeyAt;

    /// <summary>Effects the MSI controller runs itself, perfectly smooth. Rainbow ones use the chip's own colour cycle.</summary>
    private static readonly Dictionary<string, (byte Mode, bool Rainbow)> ChipEffects = new()
    {
        ["Breathing"] = (MsiGen1.Breathe, false), ["Rainbow breathing"] = (MsiGen1.Breathe, true),
        ["Wave"] = (MsiGen1.Wave, true), ["Colour ring"] = (MsiGen1.ColorRing, true), ["Flame"] = (MsiGen1.Flame, false),
        ["Meteor"] = (MsiGen1.Meteor, false), ["Rainbow meteor"] = (MsiGen1.Meteor, true),
        ["Lightning"] = (MsiGen1.Lightning, false), ["Rainbow lightning"] = (MsiGen1.Lightning, true),
    };

    /// <summary>Chip effects run on the MSI controller itself; everything else streams to the headers in use.</summary>
    private void PushMsi(RgbSettings s, double t, TestPattern? test, RgbDeviceInfo d)
    {
        if (_hwShown != null) return; // a Claude signal is breathing on the controller
        var builtIn = test == null && ChipEffects.ContainsKey(s.Effect);
        var key = builtIn ? $"{s.Effect}|{s.Color}|{s.Speed}|{s.Brightness}|{Volatile.Read(ref _revision)}" : "advanced";
        // Re-sent every few seconds: OpenRGB resets the controller to per-LED mode whenever it starts.
        if (key != _msiKey || builtIn && (DateTime.UtcNow - _msiKeyAt).TotalSeconds > 3)
        {
            MsiGen1.Write(builtIn ? BuiltInEffect(s) : MsiGen1.Advanced);
            (_msiKey, _msiKeyAt) = (key, DateTime.UtcNow);
        }
        if (builtIn) return;
        var frame = new Rgb[d.LedCount];
        RenderDevice(s, t, test, d, frame);
        Calibrate(s, d, frame);
        foreach (var z in d.Zones)
            if (!s.UnusedZones.Contains(z.Key) || test?.Zone == z.Key || test?.Zone == z.Name) // Identify still reaches any header
                MsiGen1.SendLeds(z.Name, frame.AsSpan(z.Start, z.Count));
    }

    private byte[] BuiltInEffect(RgbSettings s)
    {
        var bright = Math.Clamp(s.Brightness / 100.0, 0, 1);
        int speed = s.Speed < 34 ? 0 : s.Speed < 67 ? 1 : 2;
        var (mode, rainbow) = ChipEffects[s.Effect];
        if (rainbow) return MsiGen1.Areas(MsiGen1.Advanced, mode, null, (int)Math.Round(bright * 5), speed);
        var c = Rgb.Parse(s.Color).Scale(bright);
        return MsiGen1.Areas(MsiGen1.Advanced, mode, MsiGen1.Rows.Select(z => HwColor(s, c, z)).ToArray(), 5, speed);
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(1000);
        if (_hwSaved != null) try { MsiGen1.Write(_hwSaved); } catch { }
        lock (_lock) Disconnect();
    }

    // ---- MSI Mystic Light service helpers (it fights OpenRGB for the motherboard's USB controller) ----

    public const string MysticService = "Mystic_Light_Service";

    public static string MysticLightState()
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"query {MysticService}")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            if (output.Contains("RUNNING")) return "Running";
            if (output.Contains("STOPPED")) return "Stopped";
            return output.Contains("1060") ? "Not installed" : "Unknown";
        }
        catch { return "Unknown"; }
    }

    public static async Task<bool> SetMysticLight(bool run)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"{(run ? "start" : "stop")} {MysticService}")
            { UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            await Task.Delay(800);
            return true;
        }
        catch { return false; }
    }
}
