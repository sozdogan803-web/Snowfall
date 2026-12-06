using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Snowfall.Controls;
using Snowfall.Core;

namespace Snowfall.ViewModels;

/// <summary>The rating sheet shown while the Noise Lab waits for the user's ear.</summary>
public sealed class RatingSheet
{
    public NoisePrompt Prompt { get; init; } = null!;
    public TaskCompletionSource<int?> Result { get; } = new();
    public string Title => $"How loud is it? ({Prompt.Index} of {Prompt.Count})";
    public string Detail => $"{Prompt.TargetName} at {Prompt.Percent:0}%" + (Prompt.Rpm is { } r ? $" · {r:0} RPM" : "");
    public IReadOnlyList<int> Values { get; } = Enumerable.Range(0, 11).ToList();
}

public sealed record ThermalRow(string Fan, string Rpm, string Cpu, string Gpu, string Flags);
public sealed record NoiseRow(string Target, string Fan, string Rpm, int Rating, string Label);

public sealed class LabsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    public LabRunner Runner { get; }

    public ICommand StartThermalCommand { get; }
    public ICommand StartNoiseCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand RateCommand { get; }
    public ICommand CancelRatingCommand { get; }
    public ICommand BuildPresetsCommand { get; }
    public ICommand AskAssistantCommand { get; }
    public ICommand ToggleCpuStressCommand { get; }
    public ICommand ToggleGpuStressCommand { get; }

    public ObservableCollection<ThermalRow> ThermalRows { get; } = new();
    public ObservableCollection<NoiseRow> NoiseRows { get; } = new();

    /// <summary>True when the running lab was started by the assistant (it gets a follow-up message when done).</summary>
    public bool StartedByAssistant { get; private set; }
    public event Action<string, bool>? Finished; // kind, startedByAssistant

    public LabsViewModel(MainViewModel main)
    {
        _main = main;
        Runner = new LabRunner(main.Engine, main.Stress, () => main.Fans.ToDictionary(f => f.Id, f => f.Name));
        Runner.Changed += () => Application.Current.Dispatcher.BeginInvoke(Sync);
        Runner.Finished += kind => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            var byAi = StartedByAssistant;
            StartedByAssistant = false;
            if (_main.Sheet is RatingSheet) _main.Sheet = null;
            PendingRatingSheet = null;
            LoadResults();
            Finished?.Invoke(kind, byAi);
        });

        StartThermalCommand = new RelayCommand(() => Guard(() => StartThermal(ParseSteps(ThermalSteps), ThermalSeconds, ThermalLoad, null, false)), () => !Busy);
        StartNoiseCommand = new RelayCommand(() => Guard(() => StartNoise(ParseSteps(NoiseSteps), NoisePerFan, null, false)), () => !Busy);
        StopCommand = new RelayCommand(() => Runner.Cancel(), () => Busy);
        RateCommand = new RelayCommand(p => { if (p is int v) SubmitRating(v); else if (p is string s && int.TryParse(s, out var i)) SubmitRating(i); });
        CancelRatingCommand = new RelayCommand(() => { (PendingRatingSheet?.Result)?.TrySetResult(null); });
        BuildPresetsCommand = new RelayCommand(BuildPresets, () => Runner.Store.Thermal != null || Runner.Store.Noise != null);
        AskAssistantCommand = new RelayCommand(() =>
        {
            _main.Navigate("assistant");
            _main.Assistant.Send("Use my Thermal Lab and Noise Lab results to design optimized fan curve presets for quiet desktop use, gaming, and maximum cooling. Explain the trade-offs briefly, then save them.");
        });
        ToggleCpuStressCommand = new RelayCommand(() => { if (_main.Stress.CpuRunning) _main.Stress.StopCpu(); else _main.Stress.StartCpu(); RaiseStress(); }, () => !Busy);
        ToggleGpuStressCommand = new RelayCommand(() => { if (_main.Stress.GpuRunning) _main.Stress.StopGpu(); else _main.Stress.StartGpu(); RaiseStress(); }, () => !Busy);

        LoadResults();
    }

    private static void Guard(Action a)
    {
        try { a(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Snowfall Labs", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // ---------------- configuration (bound to the Labs page)

    private string _thermalSteps = "100, 80, 60, 45, 30";
    private int _thermalSeconds = 90;
    private string _thermalLoad = "both";
    private string _noiseSteps = "20, 30, 40, 50, 60, 70, 85, 100";
    private bool _noisePerFan;

    public string ThermalSteps { get => _thermalSteps; set { if (Set(ref _thermalSteps, value)) OnPropertyChanged(nameof(ThermalEstimate)); } }
    public int ThermalSeconds { get => _thermalSeconds; set { if (Set(ref _thermalSeconds, Math.Clamp(value, 20, 900))) OnPropertyChanged(nameof(ThermalEstimate)); } }
    public string ThermalLoad { get => _thermalLoad; set { if (Set(ref _thermalLoad, value)) { OnPropertyChanged(nameof(LoadCpu)); OnPropertyChanged(nameof(LoadGpu)); OnPropertyChanged(nameof(LoadBoth)); } } }
    public bool LoadCpu { get => ThermalLoad == "cpu"; set { if (value) ThermalLoad = "cpu"; } }
    public bool LoadGpu { get => ThermalLoad == "gpu"; set { if (value) ThermalLoad = "gpu"; } }
    public bool LoadBoth { get => ThermalLoad == "both"; set { if (value) ThermalLoad = "both"; } }
    public string NoiseSteps { get => _noiseSteps; set { if (Set(ref _noiseSteps, value)) OnPropertyChanged(nameof(NoiseEstimate)); } }
    public bool NoisePerFan { get => _noisePerFan; set { if (Set(ref _noisePerFan, value)) OnPropertyChanged(nameof(NoiseEstimate)); } }

    public string ThermalEstimate
    {
        get
        {
            var n = ParseSteps(ThermalSteps).Count;
            return $"{n} steps · about {Math.Ceiling(n * ThermalSeconds / 60.0):0} min";
        }
    }

    public string NoiseEstimate
    {
        get
        {
            var n = ParseSteps(NoiseSteps).Count * (NoisePerFan ? Math.Max(1, _main.Fans.Count(f => f.CanControl && f.Kind is ChannelKind.Cpu or ChannelKind.System)) : 1);
            return $"{n} ratings · about {Math.Ceiling(n * 12 / 60.0):0} min";
        }
    }

    public static List<double> ParseSteps(string text) =>
        text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => double.TryParse(s.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(v => !double.IsNaN(v)).Select(v => Math.Clamp(v, 0, 100)).Distinct().ToList();

    // ---------------- run state

    public bool Busy => Runner.Busy;
    public string Status => Runner.Status;
    public double Progress => Runner.Progress * 100;
    public string State => Runner.State;
    public bool CpuStressRunning => _main.Stress.CpuRunning;
    public bool GpuStressRunning => _main.Stress.GpuRunning;
    public string GpuStressStatus => _main.Stress.GpuStatus;

    private void RaiseStress()
    {
        OnPropertyChanged(nameof(CpuStressRunning));
        OnPropertyChanged(nameof(GpuStressRunning));
        OnPropertyChanged(nameof(GpuStressStatus));
    }

    private void Sync()
    {
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(State));
        RaiseStress();
        _main.NavFor("labs")?.Refresh();
        CommandManager.InvalidateRequerySuggested();
    }

    public void StartThermal(IReadOnlyList<double> steps, int seconds, string load, IReadOnlyList<string>? fanIds, bool byAssistant)
    {
        // Checked before anything else: stopping the stress test below would wreck a running lab's data.
        if (Runner.Busy) throw new InvalidOperationException("A lab is already running.");
        if (steps.Count == 0) throw new ArgumentException("Give at least one fan speed step.");
        load = load.ToLowerInvariant();
        if (load is not ("cpu" or "gpu" or "both")) throw new ArgumentException("load must be cpu, gpu or both.");
        if (_main.Stress.CpuRunning || _main.Stress.GpuRunning) _main.Stress.StopAll();
        StartedByAssistant = byAssistant;
        _ = Runner.RunThermalAsync(steps, seconds, load, fanIds);
        Sync();
    }

    public void StartNoise(IReadOnlyList<double> steps, bool perFan, IReadOnlyList<string>? fanIds, bool byAssistant)
    {
        if (Runner.Busy) throw new InvalidOperationException("A lab is already running.");
        if (steps.Count == 0) throw new ArgumentException("Give at least one fan speed step.");
        StartedByAssistant = byAssistant;
        _ = Runner.RunNoiseAsync(steps, perFan, fanIds, AskRating);
        Sync();
    }

    // ---------------- noise rating

    private RatingSheet? _pending;
    public RatingSheet? PendingRatingSheet { get => _pending; private set => Set(ref _pending, value); }

    private Task<int?> AskRating(NoisePrompt prompt)
    {
        var sheet = new RatingSheet { Prompt = prompt };
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            PendingRatingSheet = sheet;
            if (_main.Sheet is not TextSheet) _main.Sheet = sheet;
        });
        return sheet.Result.Task;
    }

    /// <summary>Submits a rating for the step that is waiting (from the sheet or from the assistant).</summary>
    public bool SubmitRating(int rating)
    {
        var sheet = PendingRatingSheet;
        if (sheet == null) return false;
        PendingRatingSheet = null;
        if (_main.Sheet == sheet) _main.Sheet = null;
        return sheet.Result.TrySetResult(Math.Clamp(rating, 0, 10));
    }

    // ---------------- results

    public bool HasThermal => ThermalRows.Count > 0;
    public bool HasNoise => NoiseRows.Count > 0;
    public string ThermalSummary { get; private set; } = "";
    public string NoiseSummary { get; private set; } = "";
    public string Insight { get; private set; } = "";
    public IReadOnlyList<ChartSeries> ThermalChart { get; private set; } = Array.Empty<ChartSeries>();
    public IReadOnlyList<ChartSeries> NoiseChart { get; private set; } = Array.Empty<ChartSeries>();

    private static readonly Color[] Palette =
    {
        Color.FromRgb(0x2F, 0x8C, 0xFF), Color.FromRgb(0xFF, 0x3B, 0x30), Color.FromRgb(0x4C, 0xD9, 0x64),
        Color.FromRgb(0xFF, 0x95, 0x00), Color.FromRgb(0x58, 0x56, 0xD6), Color.FromRgb(0x8E, 0x8E, 0x93),
    };

    public void LoadResults()
    {
        var store = Runner.Store;
        ThermalRows.Clear();
        NoiseRows.Clear();

        if (store.Thermal is { } th)
        {
            foreach (var s in th.Steps)
            {
                var flags = new List<string>();
                if (s.Throttled) flags.Add("CPU at throttle limit");
                if (s.AbortedForSafety) flags.Add("stopped early (safety)");
                ThermalRows.Add(new ThermalRow($"{s.FanPercent:0}%",
                    s.FanRpm.Count > 0 ? $"{s.FanRpm.Values.Average():0}" : "—",
                    s.CpuAvg is { } c ? $"{c:0.0} °C (max {s.CpuMax:0})" : "—",
                    s.GpuAvg is { } g ? $"{g:0.0} °C (max {s.GpuMax:0})" : "—",
                    string.Join(", ", flags)));
            }
            ThermalSummary = $"{th.When:g} · load: {th.Load.ToUpperInvariant()} · {th.SecondsPerStep}s per step" +
                             (th.IdleCpu is { } ic ? $" · idle CPU {ic:0} °C" : "") + (th.Completed ? "" : " · incomplete");
            var series = new List<ChartSeries>
            {
                new("CPU °C", Palette[0], th.Steps.Where(s => s.CpuAvg.HasValue).Select(s => new Point(s.FanPercent, s.CpuAvg!.Value)).OrderBy(p => p.X).ToList()),
            };
            if (th.Steps.Any(s => s.GpuAvg.HasValue))
                series.Add(new("GPU °C", Palette[1], th.Steps.Where(s => s.GpuAvg.HasValue).Select(s => new Point(s.FanPercent, s.GpuAvg!.Value)).OrderBy(p => p.X).ToList()));
            ThermalChart = series;
        }
        else ThermalChart = Array.Empty<ChartSeries>();

        if (store.Noise is { } nz)
        {
            foreach (var s in nz.Samples)
                NoiseRows.Add(new NoiseRow(s.TargetName, $"{s.Percent:0}%", s.Rpm is { } r ? $"{r:0}" : "—", s.Rating, NoiseScale.Describe(s.Rating)));
            NoiseSummary = $"{nz.When:g} · {(nz.PerFan ? "each fan separately" : "all fans together")}" + (nz.Completed ? "" : " · incomplete");
            NoiseChart = nz.Samples.GroupBy(s => s.TargetName).Select((g, i) =>
                new ChartSeries(g.Key, Palette[i % Palette.Length], g.Select(s => new Point(s.Percent, s.Rating)).OrderBy(p => p.X).ToList())).ToList();
        }
        else NoiseChart = Array.Empty<ChartSeries>();

        Insight = store.Thermal != null || store.Noise != null ? LabOptimizer.Analyze(store.Thermal, store.Noise).Summary : "";
        foreach (var p in new[] { nameof(HasThermal), nameof(HasNoise), nameof(ThermalSummary), nameof(NoiseSummary), nameof(ThermalChart), nameof(NoiseChart), nameof(Insight) })
            OnPropertyChanged(p);
    }

    private void BuildPresets()
    {
        var store = Runner.Store;
        var presets = LabOptimizer.BuildPresets(store.Thermal, store.Noise, _main.Engine.Hardware.Channels, _main.CpuTempId);
        foreach (var p in presets) _main.AddOrReplacePreset(p);
        _main.ApplyPreset(presets[1].Name);
        _main.SaveNow();
        MessageBox.Show($"Created {string.Join(", ", presets.Select(p => p.Name))} and switched to {presets[1].Name}.\n\nPick them from \"My Presets\" in the toolbar or the tray menu.",
            "Snowfall Labs", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
