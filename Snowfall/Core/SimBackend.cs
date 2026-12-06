namespace Snowfall.Core;

/// <summary>
/// A believable thermal model used when hardware access is unavailable (no admin / no PawnIO) or with --demo.
/// It reacts to the stress tester, so the labs and the assistant can be tried end to end.
/// </summary>
public sealed class SimBackend : IHardwareBackend
{
    private readonly Func<(bool cpu, bool gpu)> _stress;
    private readonly List<SimChannel> _channels = new();
    private readonly TempSensor _cpu, _ccd, _board, _gpu, _gpuHot, _nvme;
    private readonly LoadSensor _cpuLoad, _gpuLoad;
    private readonly Random _rng = new(7);
    private double _time;

    public bool IsSimulated => true;
    public string Description => "Demo mode · simulated MSI X870E board";
    public IReadOnlyList<FanChannel> Channels => _channels;
    public IReadOnlyList<TempSensor> Temps { get; }
    public IReadOnlyList<LoadSensor> Loads { get; }

    public SimBackend(Func<(bool cpu, bool gpu)> stress)
    {
        _stress = stress;
        void Add(string id, string name, ChannelKind kind, double maxRpm, string group = "Motherboard") =>
            _channels.Add(new SimChannel(maxRpm) { Id = id, DefaultName = name, Kind = kind, Group = group });

        Add("/sim/sio/control/0", "CPU Fan", ChannelKind.Cpu, 1850);
        Add("/sim/sio/control/1", "Pump Fan", ChannelKind.Pump, 2900);
        Add("/sim/sio/control/2", "System Fan #1", ChannelKind.System, 1500);
        Add("/sim/sio/control/3", "System Fan #2", ChannelKind.System, 1500);
        Add("/sim/sio/control/4", "System Fan #3", ChannelKind.System, 1200);
        Add("/sim/sio/control/5", "System Fan #4", ChannelKind.System, 1200);
        Add("/sim/gpu/control/0", "GPU Fan 1", ChannelKind.Gpu, 3000, "Graphics");
        Add("/sim/gpu/control/1", "GPU Fan 2", ChannelKind.Gpu, 3000, "Graphics");

        _cpu = new TempSensor { Id = "/sim/cpu/temperature/0", Name = "CPU · Core (Tctl/Tdie)", Group = "CPU", IsCpu = true, Value = 42 };
        _ccd = new TempSensor { Id = "/sim/cpu/temperature/1", Name = "CPU · CCD1 (Tdie)", Group = "CPU", IsCpu = true, Value = 40 };
        _board = new TempSensor { Id = "/sim/sio/temperature/0", Name = "Board · System", Group = "Motherboard", Value = 33 };
        _gpu = new TempSensor { Id = "/sim/gpu/temperature/0", Name = "RTX 5070 Ti · GPU Core", Group = "Graphics", IsGpu = true, Value = 38 };
        _gpuHot = new TempSensor { Id = "/sim/gpu/temperature/1", Name = "RTX 5070 Ti · GPU Hot Spot", Group = "Graphics", IsGpu = true, Value = 46 };
        _nvme = new TempSensor { Id = "/sim/nvme/temperature/0", Name = "NVMe SSD · Temperature", Group = "Storage", Value = 41 };
        Temps = new[] { _cpu, _ccd, _board, _gpu, _gpuHot, _nvme };

        _cpuLoad = new LoadSensor { Id = "/sim/cpu/load/0", Name = "CPU" };
        _gpuLoad = new LoadSensor { Id = "/sim/gpu/load/0", Name = "GPU" };
        Loads = new[] { _cpuLoad, _gpuLoad };
    }

    private double Airflow(params ChannelKind[] kinds)
    {
        var list = _channels.Where(c => kinds.Contains(c.Kind)).ToList();
        return list.Count == 0 ? 0.5 : list.Average(c => c.Effective / 100.0);
    }

    public void Update(double dt)
    {
        _time += dt;
        var (cpuStress, gpuStress) = _stress();
        double cpuLoad = cpuStress ? 100 : 4 + 6 * (0.5 + 0.5 * Math.Sin(_time / 7)) + _rng.NextDouble() * 3;
        double gpuLoad = gpuStress ? 99 : 2 + _rng.NextDouble() * 4;
        _cpuLoad.Value = (float)cpuLoad;
        _gpuLoad.Value = (float)gpuLoad;

        // Auto mode follows a stock-BIOS style curve on CPU temp.
        foreach (var c in _channels)
        {
            var source = c.Kind == ChannelKind.Gpu ? _gpu.Value ?? 40 : _cpu.Value ?? 40;
            c.Step(dt, source, _rng);
        }

        double cpuCooling = 0.25 + 0.55 * Airflow(ChannelKind.Cpu, ChannelKind.Pump) + 0.2 * Airflow(ChannelKind.System);
        double caseAir = 0.3 + 0.7 * Airflow(ChannelKind.System);
        double ambient = 26 + (1 - caseAir) * 6 + (gpuLoad / 100.0) * 4 * (1.2 - caseAir);
        // 7800X3D: ~85 W under all-core load, hard throttle at 89 °C.
        double cpuTarget = ambient + 8 + cpuLoad / 100.0 * 62 / (0.55 + cpuCooling);
        cpuTarget = Math.Min(cpuTarget, 89.5);
        double gpuCooling = 0.2 + 0.8 * Airflow(ChannelKind.Gpu);
        double gpuTarget = ambient + 6 + gpuLoad / 100.0 * 58 / (0.6 + gpuCooling * 0.9);

        Approach(_cpu, cpuTarget + (_rng.NextDouble() - 0.5) * 1.2, dt, 0.25);
        _ccd.Value = _cpu.Value - 1.5f;
        Approach(_gpu, gpuTarget, dt, 0.08);
        _gpuHot.Value = _gpu.Value + 8 + (float)(gpuLoad / 100 * 6);
        Approach(_board, ambient + 6, dt, 0.03);
        Approach(_nvme, ambient + 12 + (1 - caseAir) * 8, dt, 0.02);

        foreach (var t in Temps)
        {
            t.Min = t.Min is { } mn ? Math.Min(mn, t.Value ?? mn) : t.Value;
            t.Max = t.Max is { } mx ? Math.Max(mx, t.Value ?? mx) : t.Value;
        }
    }

    private static void Approach(TempSensor s, double target, double dt, double rate)
    {
        var v = s.Value ?? (float)target;
        s.Value = (float)(v + (target - v) * (1 - Math.Exp(-rate * dt)));
    }

    public void RestoreDefaults()
    {
        foreach (var c in _channels) c.SetAuto();
    }

    public void Dispose() { }

    private sealed class SimChannel : FanChannel
    {
        private readonly double _maxRpm;
        private double? _manual;
        public double Effective { get; private set; } = 35;

        public SimChannel(double maxRpm) { _maxRpm = maxRpm; }

        public override bool CanControl => true;
        public override void SetPercent(double percent) => _manual = Math.Clamp(percent, 0, 100);
        public override void SetAuto() => _manual = null;
        public override void Refresh() { }

        public void Step(double dt, double sourceTemp, Random rng)
        {
            double target = _manual ?? (Kind == ChannelKind.Pump ? 100 : Math.Clamp(30 + (sourceTemp - 40) * 1.6, 30, 100));
            if (Kind == ChannelKind.Gpu && _manual == null && sourceTemp < 50) target = 0; // zero-RPM mode
            Effective += (target - Effective) * (1 - Math.Exp(-1.5 * dt));
            Percent = (float)Effective;
            // Fans stall below ~12% and spin roughly linearly above that.
            double rpm = Effective < 12 ? 0 : _maxRpm * (0.18 + 0.82 * (Effective - 12) / 88.0);
            Rpm = (float)Math.Max(0, rpm + (rng.NextDouble() - 0.5) * 18);
        }
    }
}
