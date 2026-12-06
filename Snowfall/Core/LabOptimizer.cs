namespace Snowfall.Core;

/// <summary>
/// Turns Thermal Lab (fan % → sustained temperature) and Noise Lab (fan % → loudness rating) results into
/// curves. Deterministic, so it works without the assistant; the assistant can refine the result further.
/// </summary>
public static class LabOptimizer
{
    public sealed record Insight(double QuietPercent, double ComfortPercent, double CoolPercent, string Summary);

    /// <summary>Loudness rating (0–10) at a fan percentage, interpolated from the Noise Lab.</summary>
    public static Func<double, double> NoiseModel(NoiseResult? noise)
    {
        var pts = noise?.Samples
            .GroupBy(s => s.Percent)
            .Select(g => (p: g.Key, r: g.Max(s => (double)s.Rating))) // per-fan runs: the loudest fan dominates
            .OrderBy(x => x.p).ToList();
        if (pts == null || pts.Count == 0) return p => p / 10.0; // no data: assume loudness scales with speed
        return p => Interp(pts, p);
    }

    /// <summary>Sustained CPU temperature at full load for a fan percentage, from the Thermal Lab.</summary>
    public static Func<double, double>? ThermalModel(ThermalResult? thermal)
    {
        var pts = thermal?.Steps.Where(s => s.CpuAvg.HasValue)
            .Select(s => (p: s.FanPercent, t: s.CpuAvg!.Value)).OrderBy(x => x.p).ToList();
        if (pts == null || pts.Count < 2) return null;
        return p => Interp(pts, p);
    }

    private static double Interp(List<(double x, double y)> pts, double x)
    {
        if (x <= pts[0].x) return pts[0].y;
        for (int i = 1; i < pts.Count; i++)
            if (x <= pts[i].x)
            {
                var (x0, y0) = pts[i - 1];
                var (x1, y1) = pts[i];
                return x1 - x0 <= 0 ? y1 : y0 + (y1 - y0) * (x - x0) / (x1 - x0);
            }
        return pts[^1].y;
    }

    public static Insight Analyze(ThermalResult? thermal, NoiseResult? noise)
    {
        var n = NoiseModel(noise);
        var t = ThermalModel(thermal);
        double quiet = 20, comfort = 20, cool = 100;
        for (int p = 20; p <= 100; p++)
        {
            if (n(p) <= 2.5) quiet = p;
            if (n(p) <= 5) comfort = p;
        }
        if (t != null)
        {
            // Below the slowest tested step the model is flat, which would wrongly claim slower fans cool just as well.
            var lowest = Math.Max(20, thermal!.Steps.Select(s => s.FanPercent).DefaultIfEmpty(20).Min());
            for (int p = 100; p >= lowest; p--)
                if (t(p) <= 82) cool = p;
                else break;
        }
        else cool = 75;
        comfort = Math.Max(comfort, quiet);

        var parts = new List<string> { $"Quiet up to {quiet:0}% · comfortable up to {comfort:0}%" };
        if (t != null)
            parts.Add(cool >= 100 && t(100) > 82
                ? $"full load reaches {t(100):0} °C even at 100%"
                : $"{cool:0}% holds full load at ≤82 °C");
        return new Insight(quiet, comfort, cool, string.Join(" · ", parts));
    }

    /// <summary>Builds three use-case presets from lab data.</summary>
    public static List<UserPreset> BuildPresets(ThermalResult? thermal, NoiseResult? noise,
        IEnumerable<FanChannel> channels, string? cpuTempId)
    {
        var i = Analyze(thermal, noise);
        double q = i.QuietPercent, c = i.ComfortPercent, k = i.CoolPercent;

        List<CurvePoint> Mono(params (double t, double p)[] pts)
        {
            var list = new List<CurvePoint>();
            double last = 0;
            foreach (var (t, p) in pts)
            {
                last = Math.Max(last, Math.Clamp(Math.Round(p), 0, 100));
                list.Add(new CurvePoint(t, last));
            }
            return list;
        }

        var defs = new (string name, string desc, List<CurvePoint> fans, double rampUp, double rampDown)[]
        {
            ("Lab · Quiet", "Browsing and office work: stays at your 'whisper' speed as long as possible.",
                Mono((40, Math.Min(q, 30)), (60, q), (72, Math.Min(c, Math.Max(q, k * 0.8))), (82, Math.Max(c, k)), (88, 100)), 8, 4),
            ("Lab · Gaming", "Mixed CPU+GPU load: comfortable noise, full cooling before throttling.",
                Mono((40, q), (58, (q + c) / 2), (70, Math.Max(c, k * 0.9)), (80, Math.Max(c, k)), (86, 100)), 20, 8),
            ("Lab · Max Cooling", "Rendering and benchmarks: the lowest temperatures your fans can deliver.",
                Mono((35, c), (55, Math.Max(c, k)), (68, 100)), 40, 10),
        };

        var result = new List<UserPreset>();
        foreach (var d in defs)
        {
            var preset = new UserPreset { Name = d.name, Description = d.desc };
            foreach (var ch in channels.Where(x => x.CanControl))
            {
                if (ch.Kind == ChannelKind.Gpu)
                {
                    preset.Channels[ch.Id] = new ChannelSettings { Mode = FanModes.Auto };
                    continue;
                }
                var pts = ch.Kind == ChannelKind.Pump
                    ? Mono((30, Math.Max(55, d.fans[0].P)), (60, 70), (75, 100))
                    : d.fans.Select(p => new CurvePoint(p.T, p.P)).ToList();
                preset.Channels[ch.Id] = new ChannelSettings
                {
                    Mode = FanModes.Curve,
                    TempSourceId = cpuTempId,
                    Points = pts,
                    Hysteresis = 3,
                    RampUp = d.rampUp,
                    RampDown = d.rampDown,
                };
            }
            result.Add(preset);
        }
        return result;
    }
}
