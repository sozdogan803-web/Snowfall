using System.IO;
using LibreHardwareMonitor.Hardware;

namespace Snowfall.Core;

public enum ChannelKind { Cpu, Pump, System, Gpu }

public abstract class FanChannel
{
    public required string Id { get; init; }
    public required string DefaultName { get; init; }
    public required string Group { get; init; }
    public ChannelKind Kind { get; init; }
    public abstract bool CanControl { get; }
    public float? Rpm { get; protected set; }
    public float? Percent { get; protected set; }
    public abstract void SetPercent(double percent);
    public abstract void SetAuto();
    public abstract void Refresh();

    public static ChannelKind Classify(string name, bool isGpu)
    {
        if (isGpu) return ChannelKind.Gpu;
        var n = name.ToLowerInvariant();
        if (n.Contains("pump")) return ChannelKind.Pump;
        if (n.Contains("cpu")) return ChannelKind.Cpu;
        return ChannelKind.System;
    }
}

public sealed class TempSensor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Group { get; init; }
    public bool IsCpu { get; init; }
    public bool IsGpu { get; init; }
    public float? Value { get; set; }
    public float? Min { get; set; }
    public float? Max { get; set; }
}

public sealed class LoadSensor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public float? Value { get; set; }
}

public interface IHardwareBackend : IDisposable
{
    bool IsSimulated { get; }
    string Description { get; }
    IReadOnlyList<FanChannel> Channels { get; }
    IReadOnlyList<TempSensor> Temps { get; }
    IReadOnlyList<LoadSensor> Loads { get; }
    void Update(double dt);
    void RestoreDefaults();
}

/// <summary>Real hardware via LibreHardwareMonitor (PawnIO driver, needs admin).</summary>
public sealed class LhmBackend : IHardwareBackend
{
    private readonly Computer _pc;
    private readonly List<IHardware> _all = new();
    private readonly List<FanChannel> _channels = new();
    private readonly List<(ISensor s, TempSensor t)> _temps = new();
    private readonly List<(ISensor s, LoadSensor l)> _loads = new();

    public bool IsSimulated => false;
    public string Description { get; private set; } = "";
    public IReadOnlyList<FanChannel> Channels => _channels;
    public IReadOnlyList<TempSensor> Temps { get; private set; } = Array.Empty<TempSensor>();
    public IReadOnlyList<LoadSensor> Loads { get; private set; } = Array.Empty<LoadSensor>();

    public LhmBackend()
    {
        _pc = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true,
            IsStorageEnabled = true,
            IsMemoryEnabled = false,
            IsNetworkEnabled = false,
        };
        _pc.Open();
        if (!DisableNvml()) App.Log("NVML switch not found (LHM changed?), GPU power reads can still crash", null);
        foreach (var hw in _pc.Hardware) Collect(hw);
        foreach (var hw in _all) hw.Update();
        Discover();
    }

    /// <summary>
    /// LHM reads NVIDIA power draw through NVML, which has killed Snowfall with an access violation .NET can't catch
    /// (a stale device handle, e.g. after a driver reset). Snowfall doesn't use those sensors, and every NVML call checks
    /// this flag first. Temperatures and GPU fans come through NVAPI and keep working.
    /// </summary>
    internal static bool DisableNvml()
    {
        try
        {
            var p = typeof(Computer).Assembly.GetType("LibreHardwareMonitor.Interop.NvidiaML")
                ?.GetProperty("IsAvailable", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            p?.SetValue(null, false);
            return p != null;
        }
        catch { return false; }
    }

    private void Collect(IHardware hw)
    {
        _all.Add(hw);
        foreach (var sub in hw.SubHardware) Collect(sub);
    }

    private void Discover()
    {
        var superIo = new List<string>();
        foreach (var hw in _all)
        {
            bool isGpu = hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
            bool isCpu = hw.HardwareType == HardwareType.Cpu;
            if (hw.HardwareType == HardwareType.SuperIO) superIo.Add(hw.Name);

            foreach (var s in hw.Sensors.Where(s => s.SensorType == SensorType.Temperature))
            {
                if (s.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase)) continue;
                _temps.Add((s, new TempSensor
                {
                    Id = s.Identifier.ToString(),
                    Name = $"{ShortHw(hw)} · {s.Name}",
                    Group = GroupOf(hw),
                    IsCpu = isCpu,
                    IsGpu = isGpu,
                }));
            }

            foreach (var s in hw.Sensors.Where(s => s.SensorType == SensorType.Load))
            {
                if ((isCpu && s.Name == "CPU Total") || (isGpu && s.Name == "GPU Core"))
                    _loads.Add((s, new LoadSensor { Id = s.Identifier.ToString(), Name = isCpu ? "CPU" : "GPU" }));
            }

            var fans = hw.Sensors.Where(s => s.SensorType == SensorType.Fan).OrderBy(s => s.Index).ToList();
            var ctrls = hw.Sensors.Where(s => s.SensorType == SensorType.Control).OrderBy(s => s.Index).ToList();
            var usedFans = new HashSet<ISensor>();
            for (int i = 0; i < ctrls.Count; i++)
            {
                var c = ctrls[i];
                var fan = fans.FirstOrDefault(f => f.Index == c.Index && !usedFans.Contains(f))
                          ?? (fans.Count == ctrls.Count ? fans[i] : null);
                if (fan != null) usedFans.Add(fan);
                var name = fan?.Name ?? c.Name;
                if (isGpu && !name.StartsWith("GPU", StringComparison.OrdinalIgnoreCase)) name = "GPU " + name;
                _channels.Add(new LhmChannel(c, fan)
                {
                    Id = c.Identifier.ToString(),
                    DefaultName = name,
                    Group = GroupOf(hw),
                    Kind = FanChannel.Classify(name, isGpu),
                });
            }
            foreach (var f in fans.Where(f => !usedFans.Contains(f)))
            {
                _channels.Add(new LhmChannel(null, f)
                {
                    Id = f.Identifier.ToString(),
                    DefaultName = f.Name,
                    Group = GroupOf(hw),
                    Kind = FanChannel.Classify(f.Name, isGpu),
                });
            }
        }

        Temps = _temps.Select(x => x.t).ToList();
        Loads = _loads.Select(x => x.l).ToList();
        var board = _pc.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Motherboard)?.Name ?? "Unknown board";
        Description = superIo.Count > 0
            ? $"{board} · {string.Join(", ", superIo)}"
            : $"{board} · no fan controller found";
    }

    private static string ShortHw(IHardware hw) => hw.HardwareType switch
    {
        HardwareType.Cpu => "CPU",
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => hw.Name.Replace("NVIDIA GeForce ", "").Replace("AMD Radeon", "Radeon"),
        HardwareType.SuperIO => "Board",
        HardwareType.Storage => hw.Name.Length > 22 ? hw.Name[..22] : hw.Name,
        _ => hw.Name,
    };

    private static string GroupOf(IHardware hw) => hw.HardwareType switch
    {
        HardwareType.Cpu => "CPU",
        HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel => "Graphics",
        HardwareType.SuperIO or HardwareType.Motherboard => "Motherboard",
        HardwareType.Storage => "Storage",
        _ => "Other",
    };

    public void Update(double dt)
    {
        foreach (var hw in _all)
        {
            try { hw.Update(); } catch { /* a flaky sensor must not stop fan control */ }
        }
        foreach (var (s, t) in _temps)
        {
            t.Value = s.Value;
            t.Min = s.Min;
            t.Max = s.Max;
        }
        foreach (var (s, l) in _loads) l.Value = s.Value;
        foreach (var c in _channels) c.Refresh();
    }

    public void RestoreDefaults()
    {
        foreach (var c in _channels)
            try { if (c.CanControl) c.SetAuto(); } catch { }
    }

    public void Dispose()
    {
        RestoreDefaults();
        try { _pc.Close(); } catch { }
    }

    private sealed class LhmChannel : FanChannel
    {
        private readonly ISensor? _ctrl;
        private readonly ISensor? _fan;

        public LhmChannel(ISensor? ctrl, ISensor? fan) { _ctrl = ctrl; _fan = fan; }

        public override bool CanControl => _ctrl?.Control != null;
        public override void SetPercent(double percent) => _ctrl?.Control?.SetSoftware((float)Math.Clamp(percent, 0, 100));
        public override void SetAuto() => _ctrl?.Control?.SetDefault();

        public override void Refresh()
        {
            Rpm = _fan?.Value;
            Percent = _ctrl?.Value;
        }
    }

    /// <summary>True when the PawnIO driver (required by LHM for motherboard access) is installed.</summary>
    public static bool PawnIoInstalled()
    {
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        return File.Exists(Path.Combine(sys, "drivers", "PawnIO.sys"))
               || Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"));
    }
}
