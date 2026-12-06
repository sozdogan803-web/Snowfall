using System.Collections.Concurrent;
using System.Diagnostics;

namespace Snowfall.Core;

public static class Curve
{
    public static double Eval(IReadOnlyList<CurvePoint> pts, double t)
    {
        if (pts.Count == 0) return 100;
        if (t <= pts[0].T) return pts[0].P;
        for (int i = 1; i < pts.Count; i++)
        {
            if (t <= pts[i].T)
            {
                var a = pts[i - 1];
                var b = pts[i];
                var span = b.T - a.T;
                return span <= 0 ? b.P : a.P + (b.P - a.P) * (t - a.T) / span;
            }
        }
        return pts[^1].P;
    }

    public static List<CurvePoint> Normalize(IEnumerable<CurvePoint> pts) =>
        pts.Select(p => new CurvePoint(Math.Clamp(Math.Round(p.T, 1), 0, 110), Math.Clamp(Math.Round(p.P, 1), 0, 100)))
           .OrderBy(p => p.T).ToList();
}

public sealed record FanReading(string Id, float? Rpm, float? Percent, double? Target, string Mode, bool Overridden);

public sealed record EngineSnapshot(
    IReadOnlyDictionary<string, float?> Temps,
    IReadOnlyDictionary<string, FanReading> Fans,
    IReadOnlyDictionary<string, float?> Loads,
    bool Emergency,
    double TickMs);

/// <summary>
/// The control loop. Owns all hardware access on a single background thread so the UI never blocks on the
/// Super I/O chip (the main reason vendor tools feel sluggish).
/// </summary>
public sealed class FanEngine : IDisposable
{
    private readonly IHardwareBackend _hw;
    private readonly Thread _thread;
    private volatile bool _stop;
    private readonly Dictionary<string, Runtime> _rt = new();
    private readonly AutoResetEvent _wake = new(false);

    /// <summary>Replaced wholesale by the UI whenever any setting changes.</summary>
    public volatile IReadOnlyDictionary<string, ChannelSettings> Settings = new Dictionary<string, ChannelSettings>();

    /// <summary>Lab/AI overrides (fan id → percent). Take precedence over settings and skip ramping.</summary>
    public ConcurrentDictionary<string, double> Overrides { get; } = new();

    public int PollMs { get; set; } = 500;
    public double EmergencyTemp { get; set; } = 92;
    public bool Emergency { get; private set; }
    public EngineSnapshot? Last { get; private set; }

    public event Action<EngineSnapshot>? Ticked;

    public IHardwareBackend Hardware => _hw;

    private sealed class Runtime
    {
        public string Mode = "";
        public double Current = double.NaN;
        public double LastSent = double.NaN;
        public double TempUsed = double.NaN;
        public DateTime LastSentAt;
        public double? Target;
        public bool Overridden;
    }

    public FanEngine(IHardwareBackend hw)
    {
        _hw = hw;
        _thread = new Thread(Loop) { IsBackground = true, Name = "Snowfall fan engine", Priority = ThreadPriority.AboveNormal };
    }

    public void Start() => _thread.Start();

    /// <summary>Apply settings immediately instead of waiting for the next tick.</summary>
    public void Poke() => _wake.Set();

    private void Loop()
    {
        var sw = Stopwatch.StartNew();
        double last = 0;
        while (!_stop)
        {
            var now = sw.Elapsed.TotalSeconds;
            var dt = last == 0 ? PollMs / 1000.0 : Math.Clamp(now - last, 0.05, 5);
            last = now;
            var t0 = sw.Elapsed.TotalMilliseconds;
            try
            {
                _hw.Update(dt);
                Tick(dt);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
            var tickMs = sw.Elapsed.TotalMilliseconds - t0;
            var snap = BuildSnapshot(tickMs);
            Last = snap;
            try { Ticked?.Invoke(snap); } catch { }
            var wait = Math.Max(20, PollMs - (int)tickMs);
            _wake.WaitOne(wait);
        }
    }

    private void Tick(double dt)
    {
        var temps = _hw.Temps;
        float? maxCpu = temps.Where(t => t.IsCpu && t.Value.HasValue).Select(t => t.Value).DefaultIfEmpty(null).Max();
        if (maxCpu is { } cpu)
        {
            if (cpu >= EmergencyTemp) Emergency = true;
            else if (cpu < EmergencyTemp - 8) Emergency = false;
        }

        var settings = Settings;
        foreach (var ch in _hw.Channels)
        {
            if (!ch.CanControl) continue;
            // One bad channel (driver error, broken saved curve) must not stop the rest, emergency 100% included.
            try { TickChannel(ch, settings, temps, dt); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
    }

    private void TickChannel(FanChannel ch, IReadOnlyDictionary<string, ChannelSettings> settings, IReadOnlyList<TempSensor> temps, double dt)
    {
        if (!_rt.TryGetValue(ch.Id, out var rt)) _rt[ch.Id] = rt = new Runtime();
        rt.Overridden = false;

        if (Emergency && ch.Kind != ChannelKind.Gpu)
        {
            Send(ch, rt, 100, force: rt.Mode != "Emergency");
            rt.Mode = "Emergency";
            rt.Target = 100;
            return;
        }

        if (Overrides.TryGetValue(ch.Id, out var ov))
        {
            rt.Overridden = true;
            rt.Target = ov;
            rt.Current = ov;
            Send(ch, rt, ov, force: rt.Mode != "Override");
            rt.Mode = "Override";
            return;
        }

        settings.TryGetValue(ch.Id, out var s);
        var mode = s?.Mode ?? FanModes.Auto;

        if (mode == FanModes.Auto)
        {
            if (rt.Mode != FanModes.Auto)
            {
                ch.SetAuto();
                rt.Mode = FanModes.Auto;
                rt.LastSent = double.NaN;
            }
            rt.Current = ch.Percent ?? 0;
            rt.Target = null;
            return;
        }

        double target;
        if (mode == FanModes.Fixed)
        {
            target = s!.FixedPercent;
        }
        else
        {
            var src = s!.TempSourceId == null ? null : temps.FirstOrDefault(t => t.Id == s.TempSourceId);
            var temp = src?.Value;
            if (temp is not { } tv)
            {
                target = 100; // fail safe: lost the sensor, run fans flat out
            }
            else
            {
                if (double.IsNaN(rt.TempUsed) || tv > rt.TempUsed || tv < rt.TempUsed - s.Hysteresis)
                    rt.TempUsed = tv;
                target = Curve.Eval(s.Points, rt.TempUsed);
            }
        }
        target = Math.Clamp(target, 0, 100);
        rt.Target = target;

        bool modeChanged = rt.Mode != mode;
        if (double.IsNaN(rt.Current) || modeChanged && rt.Mode is "Override" or "Emergency")
            rt.Current = ch.Percent ?? target;
        var delta = target - rt.Current;
        var up = Math.Max(1, s.RampUp) * dt;
        var down = Math.Max(1, s.RampDown) * dt;
        rt.Current += Math.Clamp(delta, -down, up);
        Send(ch, rt, rt.Current, force: modeChanged);
        rt.Mode = mode;
    }

    private static void Send(FanChannel ch, Runtime rt, double pct, bool force)
    {
        var now = DateTime.UtcNow;
        // Re-assert periodically: some controllers (and BIOS SmartFan) drift back otherwise.
        if (force || double.IsNaN(rt.LastSent) || Math.Abs(pct - rt.LastSent) >= 0.5 || (now - rt.LastSentAt).TotalSeconds > 5)
        {
            ch.SetPercent(pct);
            rt.LastSent = pct;
            rt.LastSentAt = now;
        }
    }

    private EngineSnapshot BuildSnapshot(double tickMs)
    {
        var temps = _hw.Temps.ToDictionary(t => t.Id, t => t.Value);
        var loads = _hw.Loads.ToDictionary(l => l.Id, l => l.Value);
        var fans = new Dictionary<string, FanReading>();
        foreach (var ch in _hw.Channels)
        {
            _rt.TryGetValue(ch.Id, out var rt);
            fans[ch.Id] = new FanReading(ch.Id, ch.Rpm, ch.Percent, rt?.Target, rt?.Mode ?? FanModes.Auto, rt?.Overridden ?? false);
        }
        return new EngineSnapshot(temps, fans, loads, Emergency, tickMs);
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(3000);
        try { _hw.RestoreDefaults(); } catch { }
        _hw.Dispose();
    }
}
