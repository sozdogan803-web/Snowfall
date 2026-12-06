using Snowfall.Core;

namespace Snowfall.ViewModels;

public sealed class TempViewModel : ObservableObject
{
    public TempSensor Sensor { get; }
    public string Id => Sensor.Id;
    public string Name => Sensor.Name;
    public string Group => Sensor.Group;

    private float? _value, _min, _max;
    public float? Value { get => _value; private set { if (Set(ref _value, value)) OnPropertyChanged(nameof(Display)); } }
    public float? Min { get => _min; private set { if (Set(ref _min, value)) OnPropertyChanged(nameof(MinDisplay)); } }
    public float? Max { get => _max; private set { if (Set(ref _max, value)) OnPropertyChanged(nameof(MaxDisplay)); } }
    public string Display => Value is { } v ? $"{v:0.0} °C" : "—";
    public string MinDisplay => Min is { } v ? $"{v:0.0} °C" : "—";
    public string MaxDisplay => Max is { } v ? $"{v:0.0} °C" : "—";

    public TempViewModel(TempSensor s) { Sensor = s; }

    public void Refresh(float? v)
    {
        Value = v.HasValue ? MathF.Round(v.Value, 1) : null;
        Min = Sensor.Min;
        Max = Sensor.Max;
    }
}

public sealed class FanViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    public FanChannel Channel { get; }
    public ChannelSettings Settings { get; }

    public string Id => Channel.Id;
    public bool CanControl => Channel.CanControl;
    public string Group => Channel.Group;
    public ChannelKind Kind => Channel.Kind;
    public bool IsGpu => Kind == ChannelKind.Gpu;

    private string _name;
    public string Name
    {
        get => _name;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? Channel.DefaultName : value.Trim();
            if (!Set(ref _name, v)) return;
            if (v == Channel.DefaultName) _main.Config.FanNames.Remove(Id);
            else _main.Config.FanNames[Id] = v;
            _main.ScheduleSave();
        }
    }

    public FanViewModel(MainViewModel main, FanChannel ch, ChannelSettings settings)
    {
        _main = main;
        Channel = ch;
        Settings = settings;
        _name = main.Config.FanNames.TryGetValue(ch.Id, out var n) ? n : ch.DefaultName;
    }

    // ---------- live readings ----------
    private float? _rpm, _percent;
    private double? _target;
    private string _liveMode = "";
    private double _currentTemp = double.NaN;
    private double[] _history = Array.Empty<double>();
    private readonly Queue<double> _hist = new();

    public float? Rpm { get => _rpm; private set { if (Set(ref _rpm, value)) OnPropertyChanged(nameof(RpmText)); } }
    public float? Percent { get => _percent; private set { if (Set(ref _percent, value)) { OnPropertyChanged(nameof(PercentText)); OnPropertyChanged(nameof(PercentValue)); } } }
    public double? Target { get => _target; private set => Set(ref _target, value); }
    public string LiveMode { get => _liveMode; private set { if (Set(ref _liveMode, value)) OnPropertyChanged(nameof(ModeBadge)); } }
    public double CurrentTemp { get => _currentTemp; private set { if (Set(ref _currentTemp, value)) OnPropertyChanged(nameof(TempText)); } }
    public double[] History { get => _history; private set => Set(ref _history, value); }

    public string RpmText => Rpm is { } r ? $"{r:0}" : "—";
    public string PercentText => Percent is { } p ? $"{p:0}%" : "—";
    public double PercentValue => Percent ?? 0;
    public string TempText => double.IsNaN(CurrentTemp) ? "—" : $"{CurrentTemp:0} °C";

    public string ModeBadge => LiveMode switch
    {
        "Override" => "LAB",
        "Emergency" => "EMERGENCY",
        _ => !CanControl ? "MONITOR" : Mode.ToUpperInvariant(),
    };

    public void Refresh(FanReading r, IReadOnlyDictionary<string, float?> temps)
    {
        Rpm = r.Rpm;
        Percent = r.Percent;
        Target = r.Target;
        LiveMode = r.Mode;
        CurrentTemp = Settings.TempSourceId != null && temps.TryGetValue(Settings.TempSourceId, out var t) && t is { } tv ? tv : double.NaN;
        _hist.Enqueue(r.Rpm ?? 0);
        while (_hist.Count > 90) _hist.Dequeue();
        History = _hist.ToArray();
    }

    // ---------- settings ----------
    public string Mode
    {
        get => Settings.Mode;
        set
        {
            if (Settings.Mode == value) return;
            if (value == FanModes.Curve)
            {
                Settings.TempSourceId ??= IsGpu ? _main.GpuTempId : _main.CpuTempId;
                if (Settings.Points.Count < 2)
                    Settings.Points = new() { new(30, 30), new(50, 40), new(65, 60), new(75, 80), new(85, 100) };
            }
            Settings.Mode = value;
            RaiseAll();
            _main.OnSettingsEdited();
        }
    }

    public bool IsAuto { get => Mode == FanModes.Auto; set { if (value) Mode = FanModes.Auto; } }
    public bool IsFixed { get => Mode == FanModes.Fixed; set { if (value) Mode = FanModes.Fixed; } }
    public bool IsCurve { get => Mode == FanModes.Curve; set { if (value) Mode = FanModes.Curve; } }

    public double FixedPercent
    {
        get => Settings.FixedPercent;
        set
        {
            value = Math.Round(Math.Clamp(value, 0, 100));
            if (Settings.FixedPercent == value) return;
            Settings.FixedPercent = value;
            OnPropertyChanged();
            _main.OnSettingsEdited();
        }
    }

    public List<CurvePoint> Points
    {
        get => Settings.Points;
        set
        {
            Settings.Points = Curve.Normalize(value);
            OnPropertyChanged();
            _main.OnSettingsEdited();
        }
    }

    public TempViewModel? TempSource
    {
        get => _main.Temps.FirstOrDefault(t => t.Id == Settings.TempSourceId);
        set
        {
            if (value == null || value.Id == Settings.TempSourceId) return;
            Settings.TempSourceId = value.Id;
            OnPropertyChanged();
            _main.OnSettingsEdited();
        }
    }

    public double Hysteresis
    {
        get => Settings.Hysteresis;
        set { Settings.Hysteresis = Math.Round(value, 1); OnPropertyChanged(); _main.OnSettingsEdited(); }
    }

    public double RampUp
    {
        get => Settings.RampUp;
        set { Settings.RampUp = Math.Round(value); OnPropertyChanged(); _main.OnSettingsEdited(); }
    }

    public double RampDown
    {
        get => Settings.RampDown;
        set { Settings.RampDown = Math.Round(value); OnPropertyChanged(); _main.OnSettingsEdited(); }
    }

    /// <summary>Copies settings from a preset/AI without marking anything as user-edited.</summary>
    public void Load(ChannelSettings s)
    {
        Settings.Mode = s.Mode;
        Settings.FixedPercent = s.FixedPercent;
        Settings.TempSourceId = s.TempSourceId ?? (IsGpu ? _main.GpuTempId : _main.CpuTempId);
        Settings.Points = Curve.Normalize(s.Points);
        Settings.Hysteresis = s.Hysteresis;
        Settings.RampUp = s.RampUp;
        Settings.RampDown = s.RampDown;
        RaiseAll();
    }

    public void RaiseAll()
    {
        foreach (var p in new[] { nameof(Mode), nameof(IsAuto), nameof(IsFixed), nameof(IsCurve), nameof(FixedPercent), nameof(Points),
                     nameof(TempSource), nameof(Hysteresis), nameof(RampUp), nameof(RampDown), nameof(ModeBadge) })
            OnPropertyChanged(p);
    }
}
