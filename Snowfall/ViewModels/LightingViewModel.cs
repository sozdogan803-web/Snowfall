using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Snowfall.Core;
using Snowfall.Rgb;

namespace Snowfall.ViewModels;

public sealed class RgbDeviceItem : ObservableObject
{
    private readonly LightingViewModel _owner;
    public RgbDeviceInfo Info { get; }
    public string Name => Info.Name;
    public string Detail => $"{Info.Type} · {Info.LedCount} LED{(Info.LedCount == 1 ? "" : "s")}";

    public RgbDeviceItem(LightingViewModel owner, RgbDeviceInfo info) { _owner = owner; Info = info; }

    public bool Enabled
    {
        get => !_owner.Settings.DisabledDevices.Contains(Name);
        set
        {
            var list = _owner.Settings.DisabledDevices.Where(d => d != Name).ToList();
            if (!value) list.Add(Name);
            _owner.Settings.DisabledDevices = list;
            OnPropertyChanged();
            _owner.Changed();
        }
    }
}

/// <summary>One ARGB header (or other zone) in the per-LED editor.</summary>
public sealed class RgbZoneItem : ObservableObject
{
    private readonly LightingViewModel _owner;
    public RgbZoneInfo Info { get; }
    public string Key => Info.Key;
    public string Name => Info.Name;
    public string Detail => $"{Info.Count} LEDs · {Info.Device}";

    public static string[] Layouts { get; } = { "Strip", "8 per fan", "12 per fan", "16 per fan", "18 per fan", "20 per fan", "24 per fan", "30 per fan", "40 per fan" };

    public ICommand PaintCommand { get; }
    public ICommand FillCommand { get; }
    public ICommand RainbowCommand { get; }
    public ICommand IdentifyCommand { get; }

    public RgbZoneItem(LightingViewModel owner, RgbZoneInfo info)
    {
        _owner = owner;
        Info = info;
        PaintCommand = new RelayCommand(p =>
        {
            if (p is not IEnumerable<int> idx) return;
            var colors = Leds.ToList();
            foreach (var i in idx) if (i >= 0 && i < colors.Count) colors[i] = _owner.Color;
            Save(colors);
        });
        FillCommand = new RelayCommand(() => Save(Enumerable.Repeat(_owner.Color, Info.Count).ToList()));
        RainbowCommand = new RelayCommand(() =>
        {
            // One full hue turn per fan ring, or across the whole strip.
            int ring = LedsPerFan > 0 ? LedsPerFan : Info.Count;
            Save(Enumerable.Range(0, Info.Count).Select(i => Rgb.Rgb.FromHsv(i % ring * 360.0 / ring, 1, 1).Hex).ToList());
        });
        IdentifyCommand = new RelayCommand(() => _owner.Service.Test =
            new RgbService.TestPattern(new Rgb.Rgb(255, 255, 255), Key, DateTime.UtcNow.AddSeconds(2.5)));
    }

    /// <summary>Hex colour per LED; unpainted LEDs show the main colour.</summary>
    public string[] Leds
    {
        get
        {
            _owner.Settings.LedColors.TryGetValue(Key, out var list);
            return Enumerable.Range(0, Info.Count).Select(i => list != null && i < list.Count ? list[i] : _owner.Color).ToArray();
        }
    }

    private void Save(List<string> colors) => _owner.SetLedColors(Key, colors);

    internal void Refresh() => OnPropertyChanged(nameof(Leds));

    private static int DefaultLedsPerFan(RgbZoneInfo z) =>
        z.Name.Contains("ARGB", StringComparison.OrdinalIgnoreCase) || z.Name.StartsWith("JAF", StringComparison.OrdinalIgnoreCase) ? 8 : 0;

    public int LedsPerFan
    {
        // Unset motherboard ARGB headers default to Corsair RS120 ARGB fans (8 LEDs each).
        get => _owner.Settings.LedsPerFan.TryGetValue(Key, out var n) ? n : DefaultLedsPerFan(Info);
        set
        {
            _owner.Settings.LedsPerFan = new Dictionary<string, int>(_owner.Settings.LedsPerFan) { [Key] = Math.Clamp(value, 0, 240) };
            OnPropertyChanged();
            OnPropertyChanged(nameof(Layout));
            _owner.Changed();
        }
    }

    /// <summary>Unticked headers are skipped on MSI boards, so the ones in use update faster.</summary>
    public bool InUse
    {
        get => !_owner.Settings.UnusedZones.Contains(Key);
        set
        {
            var list = _owner.Settings.UnusedZones.Where(z => z != Key).ToList();
            if (!value) list.Add(Key);
            _owner.Settings.UnusedZones = list;
            OnPropertyChanged();
            _owner.Changed();
        }
    }

    public string Layout
    {
        get => LedsPerFan == 0 ? "Strip" : $"{LedsPerFan} per fan";
        set => LedsPerFan = value == "Strip" ? 0 : int.TryParse(value.Split(' ')[0], out var n) ? n : 0;
    }

    public IEnumerable<string> LayoutChoices => Layouts.Contains(Layout) ? Layouts : Layouts.Append(Layout);
}

public sealed record CalibrationTarget(string Key, string Label);

public sealed class LightingViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _previewTimer;

    public RgbService Service { get; }
    public RgbSettings Settings => _main.Config.Rgb;

    public static string[] Effects { get; } =
    {
        "Static", "Breathing", "Rainbow breathing", "Spectrum", "Wave", "Colour ring", "Gradient", "Aurora",
        "Meteor", "Rainbow meteor", "Lightning", "Rainbow lightning", "Flame", "Candle", "Twinkle", "Police",
        "Temperature", "Per-LED", "Off",
    };

    public static string[] Swatches { get; } =
    {
        "#FFFFFF", "#FF3B30", "#FF9500", "#FFCC00", "#4CD964", "#5AC8FA",
        "#2F8CFF", "#5856D6", "#FF2D55", "#C644FC", "#8E8E93", "#00E5C0",
    };

    public ObservableCollection<SolidColorBrush> Preview { get; } = new();
    public ObservableCollection<RgbDeviceItem> Devices { get; } = new();

    public ICommand ConnectCommand { get; }
    public ICommand PickColorCommand { get; }
    public ICommand PickColor2Command { get; }
    public ICommand StopMysticCommand { get; }
    public ICommand StartMysticCommand { get; }

    public LightingViewModel(MainViewModel main)
    {
        _main = main;
        for (int i = 0; i < 16; i++) Preview.Add(new SolidColorBrush(Colors.Black));
        Service = new RgbService(Settings, () => _main.CpuTempNow);
        Service.Changed += () => Application.Current.Dispatcher.BeginInvoke(SyncFromService);

        ConnectCommand = new RelayCommand(async () => await Service.ConnectAsync());
        PickColorCommand = new RelayCommand(p => { if (p is string hex) Color = hex; });
        PickColor2Command = new RelayCommand(p => { if (p is string hex) Color2 = hex; });
        StopMysticCommand = new RelayCommand(async () => { await RgbService.SetMysticLight(false); RefreshMystic(); await Service.ConnectAsync(); });
        StartMysticCommand = new RelayCommand(async () => { await RgbService.SetMysticLight(true); RefreshMystic(); });
        InitCalibrationCommands();

        _previewTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Render, (_, _) => UpdatePreview(),
            Application.Current.Dispatcher);
        new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => ClearSignalIfRead(),
            Application.Current.Dispatcher).Start();
    }

    public void Start()
    {
        Service.Start();
        _ = Service.ConnectAsync();
        _previewTimer.Start();
        Task.Run(() => RgbService.MysticLightState()).ContinueWith(t => MysticState = t.Result, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void UpdatePreview()
    {
        var src = Service.Preview;
        for (int i = 0; i < Preview.Count && i < src.Length; i++)
        {
            var c = System.Windows.Media.Color.FromRgb(src[i].R, src[i].G, src[i].B);
            if (Preview[i].Color != c) Preview[i].Color = c;
        }
    }

    private void SyncFromService()
    {
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Connected));
        var names = Service.Devices.Select(d => d.Name).ToList();
        if (!names.SequenceEqual(Devices.Select(d => d.Name)))
        {
            Devices.Clear();
            foreach (var d in Service.Devices) Devices.Add(new RgbDeviceItem(this, d));
        }
        var zones = Service.Devices.SelectMany(d => d.Zones).ToList();
        if (!zones.Select(z => (z.Key, z.Count)).SequenceEqual(Zones.Select(z => (z.Key, z.Info.Count))))
        {
            Zones.Clear();
            foreach (var z in zones) Zones.Add(new RgbZoneItem(this, z));
            var keep = CalZone;
            CalTargets = new[] { new CalibrationTarget("*", "All zones") }
                .Concat(zones.Select(z => new CalibrationTarget(z.Key, z.Name))).ToList();
            OnPropertyChanged(nameof(CalTargets));
            CalZone = CalTargets.Any(c => c.Key == keep) ? keep : "*";
        }
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasZones));
        OnPropertyChanged(nameof(TestColor));
        OnPropertyChanged(nameof(IsTesting));
    }

    // ---- per-LED

    public ObservableCollection<RgbZoneItem> Zones { get; } = new();
    public bool HasZones => Zones.Count > 0;
    public string ColorLabel => IsPerLed ? "BRUSH (click or drag over LEDs · Ctrl-click paints a whole fan)" : "COLOUR";

    /// <summary>Stores a zone's per-LED colours and switches to the Per-LED effect so they show.</summary>
    public void SetLedColors(string zoneKey, List<string> colors)
    {
        Settings.LedColors = new Dictionary<string, List<string>>(Settings.LedColors) { [zoneKey] = colors.Select(c => Rgb.Rgb.Parse(c).Hex).ToList() };
        Service.Invalidate();
        if (Effect != "Per-LED") Effect = "Per-LED";
        Zones.FirstOrDefault(z => z.Key == zoneKey)?.Refresh();
        Changed();
    }

    public RgbZoneItem FindZone(string name) =>
        Zones.FirstOrDefault(z => z.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? Zones.FirstOrDefault(z => z.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Unknown zone. Zones: " + string.Join(", ", Zones.Select(z => z.Name)));

    // ---- colour calibration

    public IReadOnlyList<CalibrationTarget> CalTargets { get; private set; } = new[] { new CalibrationTarget("*", "All zones") };

    private string _calZone = "*";
    public string CalZone
    {
        get => _calZone;
        set
        {
            _calZone = string.IsNullOrEmpty(value) ? "*" : value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CalRed));
            OnPropertyChanged(nameof(CalGreen));
            OnPropertyChanged(nameof(CalBlue));
            OnPropertyChanged(nameof(CalGamma));
            OnPropertyChanged(nameof(CalNote));
        }
    }

    /// <summary>The calibration in effect for a zone: its own, else the "All zones" one, else none.</summary>
    public ColorCalibration CalibrationFor(string key) =>
        Settings.Calibration.TryGetValue(key, out var c) ? c
        : Settings.Calibration.TryGetValue("*", out var all) ? all : new ColorCalibration();

    public string CalNote => CalZone != "*" && !Settings.Calibration.ContainsKey(CalZone)
        ? "Using the All zones settings. Moving a slider gives this zone its own." : "";

    public void SetCalibration(string key, Action<ColorCalibration> edit)
    {
        var c = CalibrationFor(key).Clone();
        edit(c);
        c.Red = Math.Round(Math.Clamp(c.Red, 0, 1), 3);
        c.Green = Math.Round(Math.Clamp(c.Green, 0, 1), 3);
        c.Blue = Math.Round(Math.Clamp(c.Blue, 0, 1), 3);
        c.Gamma = Math.Round(Math.Clamp(c.Gamma, 0.5, 3), 2);
        Settings.Calibration = new Dictionary<string, ColorCalibration>(Settings.Calibration) { [key] = c };
        Service.Invalidate();
        if (key == CalZone || CalZone != "*") CalZone = CalZone; // refresh sliders
        Changed();
    }

    public void ResetCalibration(string key)
    {
        var d = new Dictionary<string, ColorCalibration>(Settings.Calibration);
        d.Remove(key);
        Settings.Calibration = d;
        Service.Invalidate();
        CalZone = CalZone;
        Changed();
    }

    public double CalRed { get => CalibrationFor(CalZone).Red * 100; set => SetCalibration(CalZone, c => c.Red = value / 100); }
    public double CalGreen { get => CalibrationFor(CalZone).Green * 100; set => SetCalibration(CalZone, c => c.Green = value / 100); }
    public double CalBlue { get => CalibrationFor(CalZone).Blue * 100; set => SetCalibration(CalZone, c => c.Blue = value / 100); }
    public double CalGamma { get => CalibrationFor(CalZone).Gamma; set => SetCalibration(CalZone, c => c.Gamma = value); }

    /// <summary>Hex of the colour being shown on the fans for a calibration photo, or null.</summary>
    public string? TestColor => Service.Test is { Until: null, Anim: null } t ? t.Color.Hex : null;
    public bool IsTesting => TestColor != null;

    public void ShowTestColor(string? hex, string? zoneKey)
    {
        Service.Test = hex == null ? null : new RgbService.TestPattern(Rgb.Rgb.Parse(hex), zoneKey is null or "*" ? null : zoneKey, null);
    }

    /// <summary>Claude Code status on the fans: "done" breathes orange, "ask" breathes red, both until "clear" or the user reads it.</summary>
    public string ClaudeSignal(string state)
    {
        if (IsTesting) return "Ignored: a calibration test colour is showing.";
        _signalTick = Environment.TickCount;
        Service.Test = state switch
        {
            "done" => new RgbService.TestPattern(new Rgb.Rgb(255, 0x40, 0), null, null, "pulse"),
            "ask" => new RgbService.TestPattern(new Rgb.Rgb(255, 0, 0), null, null, "pulse"),
            "clear" => Service.Test is { Anim: not null } ? null : Service.Test,
            _ => throw new ArgumentException("state must be done, ask or clear."),
        };
        return "Signal " + state;
    }

    private int _signalTick;

    /// <summary>"Read" = mouse or keyboard input since the signal started while Claude or Snowfall is the focused window.</summary>
    private void ClearSignalIfRead()
    {
        if (Service.Test is not { Anim: not null }) return;
        var info = new LastInputInfo { Size = 8 };
        if (!GetLastInputInfo(ref info) || unchecked((int)info.Tick - _signalTick) <= 0) return;
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        string name;
        try { name = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { return; }
        if (name is "claude" or "Snowfall") Service.Test = null;
    }

    private struct LastInputInfo { public uint Size, Tick; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo i);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    public ICommand ResetCalibrationCommand { get; private set; } = null!;
    public ICommand TestColorCommand { get; private set; } = null!;
    public ICommand StopTestCommand { get; private set; } = null!;

    private void InitCalibrationCommands()
    {
        ResetCalibrationCommand = new RelayCommand(() => ResetCalibration(CalZone));
        TestColorCommand = new RelayCommand(p => { if (p is string hex) ShowTestColor(hex, CalZone); });
        StopTestCommand = new RelayCommand(() => ShowTestColor(null, null));
    }

    internal void Changed() => _main.ScheduleSave();

    public string Status => Service.Status;
    public bool Connected => Service.Connected;
    public bool HasDevices => Devices.Count > 0;

    public bool UseOpenRgb
    {
        get => Settings.Backend == "OpenRGB";
        set
        {
            Settings.Backend = value ? "OpenRGB" : "None";
            OnPropertyChanged();
            OnPropertyChanged(nameof(UseMystic));
            Changed();
            _ = Service.ConnectAsync();
        }
    }

    public bool UseMystic { get => !UseOpenRgb; set => UseOpenRgb = !value; }

    public string Effect
    {
        get => Settings.Effect;
        set
        {
            if (!Effects.Contains(value)) return;
            Settings.Effect = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UsesColor));
            OnPropertyChanged(nameof(UsesColor2));
            OnPropertyChanged(nameof(UsesSpeed));
            OnPropertyChanged(nameof(IsPerLed));
            OnPropertyChanged(nameof(ColorLabel));
            Changed();
        }
    }

    public bool UsesColor => Effect is "Static" or "Breathing" or "Gradient" or "Per-LED" or "Flame" or "Meteor" or "Lightning" or "Twinkle";
    public bool IsPerLed => Effect is "Per-LED";
    public bool UsesColor2 => Effect is "Gradient";
    public bool UsesSpeed => Effect is not ("Static" or "Temperature" or "Per-LED" or "Off");

    public string Color
    {
        get => Settings.Color;
        set
        {
            Settings.Color = Rgb.Rgb.Parse(value).Hex;
            OnPropertyChanged();
            foreach (var z in Zones) z.Refresh(); // unpainted LEDs follow the main colour
            Changed();
        }
    }

    public string Color2
    {
        get => Settings.Color2;
        set { Settings.Color2 = Rgb.Rgb.Parse(value).Hex; OnPropertyChanged(); Changed(); }
    }

    public double Speed
    {
        get => Settings.Speed;
        set { Settings.Speed = Math.Round(Math.Clamp(value, 0, 100)); OnPropertyChanged(); Changed(); }
    }

    public double Brightness
    {
        get => Settings.Brightness;
        set { Settings.Brightness = Math.Round(Math.Clamp(value, 0, 100)); OnPropertyChanged(); Changed(); }
    }

    public string Host
    {
        get => Settings.Host;
        set { Settings.Host = string.IsNullOrWhiteSpace(value) ? "127.0.0.1" : value.Trim(); OnPropertyChanged(); Changed(); }
    }

    public int Port
    {
        get => Settings.Port;
        set { Settings.Port = Math.Clamp(value, 1, 65535); OnPropertyChanged(); Changed(); }
    }

    private string _mysticState = "Checking…";
    public string MysticState
    {
        get => _mysticState;
        private set { if (Set(ref _mysticState, value)) OnPropertyChanged(nameof(MysticRunning)); }
    }
    public bool MysticRunning => MysticState == "Running";

    private void RefreshMystic() => MysticState = RgbService.MysticLightState();

    /// <summary>Used by the assistant; applies any subset of the lighting fields.</summary>
    public void Apply(string? backend, string? effect, string? color, string? color2, double? speed, double? brightness)
    {
        if (effect != null)
        {
            var match = Effects.FirstOrDefault(e => e.Equals(effect, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException("Unknown effect. Use one of: " + string.Join(", ", Effects));
            Effect = match;
        }
        if (color != null) Color = color;
        if (color2 != null) Color2 = color2;
        if (speed != null) Speed = speed.Value;
        if (brightness != null) Brightness = brightness.Value;
        if (backend != null) UseOpenRgb = backend.Equals("openrgb", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Snapshot only (the service is offline): a board like this PC's with two painted fan headers.</summary>
    public void SeedDemo()
    {
        const string dev = "MSI MYSTIC LIGHT";
        var zones = new[] { "JAF", "JARGB 1", "JARGB 2", "JARGB 3" }.Select((z, i) => new RgbZoneInfo(dev, z, i * 40, 40)).ToList();
        Settings.Backend = "OpenRGB";
        Settings.LedsPerFan = new() { [$"{dev}/JARGB 1"] = 20, [$"{dev}/JARGB 2"] = 12 };
        Settings.Calibration = new() { ["*"] = new ColorCalibration { Red = 1, Green = 0.86, Blue = 0.74, Gamma = 2.2 } };
        Service.SeedDemo(new() { new RgbDeviceInfo(0, dev, "Motherboard", 160, zones) });
        SyncFromService();
        Zones[1].RainbowCommand.Execute(null);
        SetLedColors(Zones[2].Key, Enumerable.Range(0, 40).Select(i => i % 12 < 6 ? "#2F8CFF" : "#FF2D55").ToList());
        ShowTestColor("#FF9500", null);
        OnPropertyChanged(nameof(UseOpenRgb));
    }

    public void Dispose()
    {
        _previewTimer.Stop();
        Service.Dispose();
    }
}
