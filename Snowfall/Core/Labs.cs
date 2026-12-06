using System.IO;
using System.Text.Json;

namespace Snowfall.Core;

public sealed class ThermalStep
{
    public double FanPercent { get; set; }
    public Dictionary<string, double> FanRpm { get; set; } = new();
    public double? CpuAvg { get; set; }
    public double? CpuMax { get; set; }
    public double? GpuAvg { get; set; }
    public double? GpuMax { get; set; }
    public double? CpuLoad { get; set; }
    public double? GpuLoad { get; set; }
    public bool Throttled { get; set; }
    public bool AbortedForSafety { get; set; }
}

public sealed class ThermalResult
{
    public DateTime When { get; set; }
    public string Load { get; set; } = "cpu";
    public int SecondsPerStep { get; set; }
    public List<string> FanIds { get; set; } = new();
    public double? IdleCpu { get; set; }
    public double? IdleGpu { get; set; }
    public List<ThermalStep> Steps { get; set; } = new();
    public string? GpuBackend { get; set; }
    public bool Completed { get; set; }
}

public sealed class NoiseSample
{
    public string Target { get; set; } = "all";
    public string TargetName { get; set; } = "All fans";
    public double Percent { get; set; }
    public double? Rpm { get; set; }
    public Dictionary<string, double> FanRpm { get; set; } = new();
    public int Rating { get; set; }
}

public sealed class NoiseResult
{
    public DateTime When { get; set; }
    public bool PerFan { get; set; }
    public List<NoiseSample> Samples { get; set; } = new();
    public bool Completed { get; set; }
}

public sealed class LabStore
{
    public ThermalResult? Thermal { get; set; }
    public NoiseResult? Noise { get; set; }

    private static string FilePath => Path.Combine(AppConfig.Dir, AppConfig.Demo ? "labs-demo.json" : "labs.json");

    public static LabStore Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<LabStore>(File.ReadAllText(FilePath), AppConfig.Json) ?? new();
        }
        catch { }
        return new();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppConfig.Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, AppConfig.Json));
    }
}

public sealed record NoisePrompt(string TargetName, double Percent, double? Rpm, int Index, int Count);

public static class NoiseScale
{
    public static readonly (int value, string label)[] Labels =
    {
        (0, "Inaudible"), (2, "Whisper"), (4, "Audible"), (6, "Noticeable"), (8, "Loud"), (10, "Jet engine"),
    };

    public static string Describe(int rating) =>
        Labels.OrderBy(l => Math.Abs(l.value - rating)).First().label;
}

/// <summary>Runs the Thermal Lab (stress at fixed fan speeds) and the Noise Lab (fan steps rated by ear).</summary>
public sealed class LabRunner
{
    private readonly FanEngine _engine;
    private readonly StressTester _stress;
    private readonly Func<IReadOnlyDictionary<string, string>> _names;
    private CancellationTokenSource? _cts;

    public LabStore Store { get; } = LabStore.Load();
    public string State { get; private set; } = "Idle"; // Idle | Thermal | Noise
    public string Status { get; private set; } = "Ready";
    public double Progress { get; private set; }
    public double SafetyTemp { get; set; } = 90;
    public double GpuSafetyTemp { get; set; } = 87;

    public event Action? Changed;
    public event Action<string>? Finished; // "thermal" | "noise"

    public LabRunner(FanEngine engine, StressTester stress, Func<IReadOnlyDictionary<string, string>> names)
    {
        _engine = engine;
        _stress = stress;
        _names = names;
    }

    public bool Busy => State != "Idle";

    private void Report(string status, double progress)
    {
        Status = status;
        Progress = progress;
        Changed?.Invoke();
    }

    public void Cancel() => _cts?.Cancel();

    private IEnumerable<FanChannel> DefaultTargets(bool includeGpu) =>
        _engine.Hardware.Channels.Where(c => c.CanControl && c.Kind != ChannelKind.Pump && (includeGpu || c.Kind != ChannelKind.Gpu));

    private double? Cpu(EngineSnapshot s) => MaxOf(s, _engine.Hardware.Temps.Where(t => t.IsCpu));
    private double? Gpu(EngineSnapshot s) => MaxOf(s, _engine.Hardware.Temps.Where(t => t.IsGpu && t.Name.EndsWith("GPU Core")))
                                             ?? MaxOf(s, _engine.Hardware.Temps.Where(t => t.IsGpu));

    private static double? MaxOf(EngineSnapshot s, IEnumerable<TempSensor> sensors)
    {
        double? best = null;
        foreach (var t in sensors)
            if (s.Temps.TryGetValue(t.Id, out var v) && v is { } f && (best == null || f > best)) best = f;
        return best;
    }

    private double? Load(EngineSnapshot s, string name)
    {
        var l = _engine.Hardware.Loads.FirstOrDefault(x => x.Name == name);
        return l != null && s.Loads.TryGetValue(l.Id, out var v) ? v : null;
    }

    public Task RunThermalAsync(IReadOnlyList<double> percents, int secondsPerStep, string load, IReadOnlyList<string>? fanIds)
    {
        if (Busy) throw new InvalidOperationException("A lab is already running.");
        _cts = new CancellationTokenSource();
        State = "Thermal";
        var token = _cts.Token;
        bool useCpu = load is "cpu" or "both";
        bool useGpu = load is "gpu" or "both";
        // Pumps are never swept: a slow pump under full load starves the CPU block. They're held at 100% below.
        var targets = fanIds is { Count: > 0 }
            ? _engine.Hardware.Channels.Where(c => fanIds.Contains(c.Id) && c.CanControl && c.Kind != ChannelKind.Pump).ToList()
            : DefaultTargets(useGpu).ToList();
        var pumps = _engine.Hardware.Channels.Where(c => c.CanControl && c.Kind == ChannelKind.Pump && !targets.Contains(c)).ToList();
        var steps = percents.Select(p => Math.Clamp(p, 0, 100)).Distinct().OrderByDescending(p => p).ToList();
        secondsPerStep = Math.Clamp(secondsPerStep, 20, 900);

        var result = new ThermalResult
        {
            When = DateTime.Now,
            Load = load,
            SecondsPerStep = secondsPerStep,
            FanIds = targets.Select(t => t.Id).ToList(),
        };
        Store.Thermal = result;

        return Task.Run(async () =>
        {
            try
            {
                var snap = _engine.Last;
                if (snap != null)
                {
                    result.IdleCpu = Cpu(snap);
                    result.IdleGpu = Gpu(snap);
                }
                foreach (var p in pumps) _engine.Overrides[p.Id] = 100;
                if (useCpu) _stress.StartCpu();
                if (useGpu) _stress.StartGpu();

                for (int i = 0; i < steps.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var pct = steps[i];
                    foreach (var t in targets) _engine.Overrides[t.Id] = pct;
                    _engine.Poke();

                    var samples = new List<(double? cpu, double? gpu, double? cl, double? gl, Dictionary<string, double> rpm)>();
                    var start = DateTime.UtcNow;
                    int hot = 0;
                    var step = new ThermalStep { FanPercent = pct };
                    while ((DateTime.UtcNow - start).TotalSeconds < secondsPerStep)
                    {
                        await Task.Delay(500, token);
                        var s = _engine.Last;
                        if (s == null) continue;
                        var rpm = targets.ToDictionary(t => t.Id, t => (double)(s.Fans.TryGetValue(t.Id, out var r) ? r.Rpm ?? 0 : 0));
                        var c = Cpu(s);
                        var g = Gpu(s);
                        samples.Add((c, g, Load(s, "CPU"), Load(s, "GPU"), rpm));
                        // Emergency mode overrides the step's fan speed, so its readings would be wrong: treat it as too hot.
                        hot = c >= SafetyTemp || g >= GpuSafetyTemp || s.Emergency ? hot + 1 : 0;
                        var elapsed = (DateTime.UtcNow - start).TotalSeconds;
                        Report($"Step {i + 1}/{steps.Count} · fans {pct:0}% · CPU {c:0} °C · {secondsPerStep - elapsed:0}s left",
                            (i + elapsed / secondsPerStep) / steps.Count);
                        if (hot >= 6)
                        {
                            step.AbortedForSafety = true;
                            break;
                        }
                    }

                    // Steady state = last third of the step.
                    var window = samples.Skip(samples.Count * 2 / 3).ToList();
                    if (window.Count == 0) window = samples;
                    step.CpuAvg = Avg(window.Select(w => w.cpu));
                    step.CpuMax = window.Select(w => w.cpu).Max();
                    step.GpuAvg = Avg(window.Select(w => w.gpu));
                    step.GpuMax = window.Select(w => w.gpu).Max();
                    step.CpuLoad = Avg(window.Select(w => w.cl));
                    step.GpuLoad = Avg(window.Select(w => w.gl));
                    step.Throttled = step.CpuMax >= 88.5;
                    foreach (var t in targets)
                        step.FanRpm[_names().TryGetValue(t.Id, out var n) ? n : t.DefaultName] =
                            Math.Round(window.Average(w => w.rpm.GetValueOrDefault(t.Id)));
                    result.Steps.Add(step);
                    Store.Save();
                    if (step.AbortedForSafety) break; // lower fan speeds would only be hotter
                }
                result.GpuBackend = useGpu ? _stress.GpuStatus : null;
                result.Completed = true;
                Report("Thermal Lab finished", 1);
            }
            catch (OperationCanceledException)
            {
                Report("Thermal Lab cancelled", Progress);
            }
            catch (Exception ex)
            {
                Report("Thermal Lab failed: " + ex.Message, Progress);
            }
            finally
            {
                // Fans first: nothing that throws below may leave them held at a lab speed.
                _engine.Overrides.Clear();
                _engine.Poke();
                try { _stress.StopAll(); } catch { }
                try { Store.Save(); } catch { }
                State = "Idle";
                Changed?.Invoke();
                Finished?.Invoke("thermal");
            }
        });
    }

    public Task RunNoiseAsync(IReadOnlyList<double> percents, bool perFan, IReadOnlyList<string>? fanIds,
        Func<NoisePrompt, Task<int?>> askRating, int settleSeconds = 6)
    {
        if (Busy) throw new InvalidOperationException("A lab is already running.");
        _cts = new CancellationTokenSource();
        State = "Noise";
        var token = _cts.Token;
        var targets = fanIds is { Count: > 0 }
            ? _engine.Hardware.Channels.Where(c => fanIds.Contains(c.Id) && c.CanControl && c.Kind != ChannelKind.Pump).ToList()
            : DefaultTargets(false).ToList();
        var steps = percents.Select(p => Math.Clamp(p, 0, 100)).Distinct().OrderBy(p => p).ToList();
        double floor = steps.FirstOrDefault(20);
        var groups = perFan
            ? targets.Select(t => (id: t.Id, name: _names().TryGetValue(t.Id, out var n) ? n : t.DefaultName, fans: new List<FanChannel> { t })).ToList()
            : new() { (id: "all", name: "All case & CPU fans", fans: targets) };

        var result = new NoiseResult { When = DateTime.Now, PerFan = perFan };
        Store.Noise = result;
        int total = groups.Count * steps.Count, n = 0;

        return Task.Run(async () =>
        {
            try
            {
                foreach (var g in groups)
                {
                    foreach (var pct in steps)
                    {
                        token.ThrowIfCancellationRequested();
                        // Hold the other fans at the quietest step so they don't mask the one being rated.
                        foreach (var t in targets) _engine.Overrides[t.Id] = g.fans.Contains(t) ? pct : floor;
                        _engine.Poke();
                        for (int s = settleSeconds; s > 0; s--)
                        {
                            Report($"{g.name} → {pct:0}% · settling {s}s", (double)n / total);
                            await Task.Delay(1000, token);
                        }
                        var snap = _engine.Last;
                        var rpms = g.fans.ToDictionary(f => f.Id, f => (double)(snap?.Fans.GetValueOrDefault(f.Id)?.Rpm ?? 0));
                        double? avg = rpms.Count > 0 ? Math.Round(rpms.Values.Average()) : null;
                        Report($"{g.name} → {pct:0}% · waiting for your rating", (double)n / total);
                        var rating = await askRating(new NoisePrompt(g.name, pct, avg, n + 1, total)).WaitAsync(token);
                        if (rating == null) throw new OperationCanceledException();
                        result.Samples.Add(new NoiseSample
                        {
                            Target = g.id,
                            TargetName = g.name,
                            Percent = pct,
                            Rpm = avg,
                            FanRpm = rpms.ToDictionary(kv => _names().GetValueOrDefault(kv.Key) ?? kv.Key, kv => Math.Round(kv.Value)),
                            Rating = rating.Value,
                        });
                        n++;
                        Store.Save();
                    }
                }
                result.Completed = true;
                Report("Noise Lab finished", 1);
            }
            catch (OperationCanceledException)
            {
                Report("Noise Lab cancelled", Progress);
            }
            catch (Exception ex)
            {
                Report("Noise Lab failed: " + ex.Message, Progress);
            }
            finally
            {
                _engine.Overrides.Clear();
                _engine.Poke();
                try { Store.Save(); } catch { }
                State = "Idle";
                Changed?.Invoke();
                Finished?.Invoke("noise");
            }
        });
    }

    private static double? Avg(IEnumerable<double?> xs)
    {
        var l = xs.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        return l.Count == 0 ? null : Math.Round(l.Average(), 1);
    }
}
