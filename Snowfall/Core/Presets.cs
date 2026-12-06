namespace Snowfall.Core;

public static class Presets
{
    public static readonly string[] BuiltIn = { "Silent", "Balanced", "Performance", "Full Speed" };

    public static bool IsBuiltIn(string name) => BuiltIn.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static List<CurvePoint> P(params double[] tp)
    {
        var l = new List<CurvePoint>();
        for (int i = 0; i + 1 < tp.Length; i += 2) l.Add(new CurvePoint(tp[i], tp[i + 1]));
        return l;
    }

    /// <summary>Builds per-channel settings for one of the built-in presets.</summary>
    public static Dictionary<string, ChannelSettings> Build(string preset, IEnumerable<FanChannel> channels,
        string? cpuTempId, string? gpuTempId)
    {
        var result = new Dictionary<string, ChannelSettings>();
        foreach (var ch in channels.Where(c => c.CanControl))
        {
            var s = new ChannelSettings();
            if (preset.Equals("Full Speed", StringComparison.OrdinalIgnoreCase))
            {
                s.Mode = FanModes.Fixed;
                s.FixedPercent = 100;
            }
            else if (ch.Kind == ChannelKind.Gpu)
            {
                if (preset.Equals("Performance", StringComparison.OrdinalIgnoreCase) && gpuTempId != null)
                {
                    s.Mode = FanModes.Curve;
                    s.TempSourceId = gpuTempId;
                    s.Points = P(40, 30, 55, 45, 65, 65, 75, 85, 82, 100);
                }
                else s.Mode = FanModes.Auto; // keep the card's zero-RPM behaviour
            }
            else
            {
                s.Mode = FanModes.Curve;
                s.TempSourceId = cpuTempId;
                s.Hysteresis = 3;
                s.Points = (preset.ToLowerInvariant(), ch.Kind) switch
                {
                    ("silent", ChannelKind.Pump) => P(30, 50, 60, 60, 75, 80, 85, 100),
                    ("silent", _) => P(30, 20, 50, 26, 65, 40, 75, 62, 85, 100),
                    ("performance", ChannelKind.Pump) => P(30, 80, 60, 100),
                    ("performance", _) => P(30, 45, 50, 60, 60, 75, 70, 90, 80, 100),
                    (_, ChannelKind.Pump) => P(30, 60, 60, 75, 75, 100),
                    _ => P(30, 30, 50, 40, 65, 60, 75, 80, 85, 100),
                };
                if (preset.Equals("Silent", StringComparison.OrdinalIgnoreCase)) { s.RampUp = 8; s.RampDown = 4; }
                if (preset.Equals("Performance", StringComparison.OrdinalIgnoreCase)) { s.RampUp = 40; s.RampDown = 10; }
            }
            result[ch.Id] = s;
        }
        return result;
    }

    public static string? PickCpuTemp(IEnumerable<TempSensor> temps)
    {
        var cpu = temps.Where(t => t.IsCpu).ToList();
        return (cpu.FirstOrDefault(t => t.Name.Contains("Tctl")) ?? cpu.FirstOrDefault(t => t.Name.Contains("Package"))
                ?? cpu.FirstOrDefault())?.Id;
    }

    public static string? PickGpuTemp(IEnumerable<TempSensor> temps)
    {
        var gpu = temps.Where(t => t.IsGpu).ToList();
        return (gpu.FirstOrDefault(t => t.Name.EndsWith("GPU Core")) ?? gpu.FirstOrDefault())?.Id;
    }
}
