using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Snowfall.Core;

namespace Snowfall.ViewModels;

public sealed class NavItem : ObservableObject
{
    public string Key { get; }
    public string Group { get; }
    public string Glyph { get; }
    public object Page { get; }
    private readonly Func<string> _title;
    private readonly Func<string?>? _badge;

    public NavItem(string key, string group, string glyph, object page, Func<string> title, Func<string?>? badge = null)
    {
        Key = key; Group = group; Glyph = glyph; Page = page; _title = title; _badge = badge;
    }

    public string Title => _title();
    public string? Badge => _badge?.Invoke();
    public void Refresh() { OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(Badge)); }
}

public sealed class DashboardPage { public MainViewModel Main { get; init; } = null!; }
public sealed class SensorsPage { public MainViewModel Main { get; init; } = null!; }

/// <summary>A Mac-style sheet that drops from the toolbar asking for one line of text.</summary>
public sealed class TextSheet : ObservableObject
{
    private string _input = "";
    public string Title { get; init; } = "";
    public string Message { get; init; } = "";
    public string ConfirmLabel { get; init; } = "OK";
    public string Input { get => _input; set => Set(ref _input, value); }
    public TaskCompletionSource<string?> Result { get; } = new();
    public ICommand ConfirmCommand { get; }
    public ICommand CancelCommand { get; }

    public TextSheet()
    {
        ConfirmCommand = new RelayCommand(() => Result.TrySetResult(Input), () => !string.IsNullOrWhiteSpace(Input));
        CancelCommand = new RelayCommand(() => Result.TrySetResult(null));
    }
}

public sealed class MainViewModel : ObservableObject
{
    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private readonly DispatcherTimer _saveTimer;
    private int _tickPending;

    public AppConfig Config { get; }
    public FanEngine Engine { get; }
    public StressTester Stress { get; }
    public bool IsDemo => Engine.Hardware.IsSimulated;

    public ObservableCollection<FanViewModel> Fans { get; } = new();
    public ObservableCollection<TempViewModel> Temps { get; } = new();
    public ObservableCollection<NavItem> Nav { get; } = new();
    public ObservableCollection<UserPreset> UserPresets { get; } = new();

    public LightingViewModel Lighting { get; }
    public LabsViewModel Labs { get; }
    public AssistantViewModel Assistant { get; }
    public PreferencesViewModel Preferences { get; }

    public string? CpuTempId { get; }
    public string? GpuTempId { get; }

    public ICommand ApplyPresetCommand { get; }
    public ICommand SavePresetCommand { get; }
    public ICommand DeletePresetCommand { get; }
    public ICommand NavigateCommand { get; }
    public ICommand OpenFanCommand { get; }
    public ICommand BannerCommand { get; }
    public ICommand DismissBannerCommand { get; }
    public ICommand CopyCurveToAllCommand { get; }

    public MainViewModel(AppConfig config, FanEngine engine, StressTester stress, string? bannerOverride = null)
    {
        Config = config;
        Engine = engine;
        Stress = stress;
        Engine.PollMs = Config.PollMs;
        Engine.EmergencyTemp = Config.EmergencyTemp;

        var hw = engine.Hardware;
        CpuTempId = Presets.PickCpuTemp(hw.Temps);
        GpuTempId = Presets.PickGpuTemp(hw.Temps);
        foreach (var t in hw.Temps) Temps.Add(new TempViewModel(t));
        foreach (var ch in hw.Channels)
        {
            var s = Config.Channels.TryGetValue(ch.Id, out var saved) ? saved.Clone() : new ChannelSettings();
            Fans.Add(new FanViewModel(this, ch, s));
        }
        foreach (var p in Config.Presets) UserPresets.Add(p);

        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) => SaveNow(), _ui);
        _saveTimer.Stop();

        Lighting = new LightingViewModel(this);
        Labs = new LabsViewModel(this);
        Assistant = new AssistantViewModel(this);
        Preferences = new PreferencesViewModel(this);

        ApplyPresetCommand = new RelayCommand(p => { if (p is string name) ApplyPreset(name); });
        SavePresetCommand = new RelayCommand(async () => await SavePresetInteractive());
        DeletePresetCommand = new RelayCommand(p => { if (p is string n) DeletePreset(n); else if (ActivePreset != null) DeletePreset(ActivePreset); },
            p => (p as string ?? ActivePreset) is { } n && !Presets.IsBuiltIn(n) && UserPresets.Any(u => u.Name == n));
        NavigateCommand = new RelayCommand(p => { if (p is string key) Navigate(key); });
        OpenFanCommand = new RelayCommand(p => { if (p is FanViewModel f) Navigate("fan:" + f.Id); });
        BannerCommand = new RelayCommand(() => _bannerAction?.Invoke());
        DismissBannerCommand = new RelayCommand(() => BannerText = null);
        CopyCurveToAllCommand = new RelayCommand(p => { if (p is FanViewModel f) CopyCurveToAll(f); });

        BuildNav();

        if (Config.Channels.Count > 0)
        {
            // Fans were created from the saved per-fan settings; just restore the label.
            _activePreset = Config.ActivePreset;
            PublishSettings();
        }
        else ApplyPreset(Config.ActivePreset ?? "Balanced", save: false);

        SetupBanner(bannerOverride);
        Engine.Ticked += _ => { if (Interlocked.Exchange(ref _tickPending, 1) == 0) _ui.BeginInvoke(OnTick, DispatcherPriority.Background); };
    }

    // ------------------------------------------------------------------ navigation

    private void BuildNav()
    {
        var dash = new DashboardPage { Main = this };
        Nav.Add(new NavItem("overview", "SYSTEM", "", dash, () => "Overview"));
        Nav.Add(new NavItem("sensors", "SYSTEM", "", new SensorsPage { Main = this }, () => "Sensors"));
        foreach (var f in Fans)
        {
            var item = new NavItem("fan:" + f.Id, "FANS", f.IsGpu ? "" : "fan", f, () => f.Name, () => f.RpmText);
            f.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(FanViewModel.Name) or nameof(FanViewModel.RpmText)) item.Refresh(); };
            Nav.Add(item);
        }
        Nav.Add(new NavItem("lighting", "LIGHTING", "", Lighting, () => "Lighting"));
        Nav.Add(new NavItem("labs", "TOOLS", "", Labs, () => "Thermal & Noise Labs", () => Labs.Busy ? "●" : null));
        Nav.Add(new NavItem("assistant", "TOOLS", "", Assistant, () => "Assistant"));
        Nav.Add(new NavItem("preferences", "TOOLS", "", Preferences, () => "Preferences"));
        _selected = Nav[0];
    }

    private NavItem? _selected;
    public NavItem? SelectedNav
    {
        get => _selected;
        set { if (value != null && Set(ref _selected, value)) OnPropertyChanged(nameof(CurrentPage)); }
    }

    public object? CurrentPage => SelectedNav?.Page;

    public void Navigate(string key)
    {
        var item = Nav.FirstOrDefault(n => n.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                   ?? Nav.FirstOrDefault(n => n.Title.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (item != null) SelectedNav = item;
    }

    public NavItem? NavFor(string key) => Nav.FirstOrDefault(n => n.Key == key);

    // ------------------------------------------------------------------ live data

    private string _cpuTemp = "—", _gpuTemp = "—", _cpuLoad = "—", _gpuLoad = "—", _status = "";
    private double _cpuTempValue, _gpuTempValue, _cpuLoadValue, _gpuLoadValue;
    private bool _emergency;

    public string CpuTemp { get => _cpuTemp; private set => Set(ref _cpuTemp, value); }
    public string GpuTemp { get => _gpuTemp; private set => Set(ref _gpuTemp, value); }
    public string CpuLoad { get => _cpuLoad; private set => Set(ref _cpuLoad, value); }
    public string GpuLoad { get => _gpuLoad; private set => Set(ref _gpuLoad, value); }
    public double CpuTempValue { get => _cpuTempValue; private set => Set(ref _cpuTempValue, value); }
    public double GpuTempValue { get => _gpuTempValue; private set => Set(ref _gpuTempValue, value); }
    public double CpuLoadValue { get => _cpuLoadValue; private set => Set(ref _cpuLoadValue, value); }
    public double GpuLoadValue { get => _gpuLoadValue; private set => Set(ref _gpuLoadValue, value); }
    public bool Emergency { get => _emergency; private set => Set(ref _emergency, value); }
    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public string HardwareDescription => Engine.Hardware.Description;

    public double? CpuTempNow => CpuTempId != null && Engine.Last?.Temps.GetValueOrDefault(CpuTempId) is { } v ? v : null;

    private void OnTick()
    {
        Interlocked.Exchange(ref _tickPending, 0);
        var snap = Engine.Last;
        if (snap == null) return;

        foreach (var t in Temps) t.Refresh(snap.Temps.GetValueOrDefault(t.Id));
        foreach (var f in Fans)
            if (snap.Fans.TryGetValue(f.Id, out var r)) f.Refresh(r, snap.Temps);

        float? cpu = CpuTempId != null ? snap.Temps.GetValueOrDefault(CpuTempId) : null;
        float? gpu = GpuTempId != null ? snap.Temps.GetValueOrDefault(GpuTempId) : null;
        CpuTemp = cpu is { } c ? $"{c:0}°" : "—";
        GpuTemp = gpu is { } g ? $"{g:0}°" : "—";
        CpuTempValue = cpu ?? 0;
        GpuTempValue = gpu ?? 0;
        var cl = Engine.Hardware.Loads.FirstOrDefault(l => l.Name == "CPU");
        var gl = Engine.Hardware.Loads.FirstOrDefault(l => l.Name == "GPU");
        float? cpuLoad = cl != null ? snap.Loads.GetValueOrDefault(cl.Id) : null;
        float? gpuLoad = gl != null ? snap.Loads.GetValueOrDefault(gl.Id) : null;
        CpuLoad = cpuLoad is { } a ? $"{a:0}%" : "—";
        GpuLoad = gpuLoad is { } b ? $"{b:0}%" : "—";
        CpuLoadValue = cpuLoad ?? 0;
        GpuLoadValue = gpuLoad ?? 0;
        Emergency = snap.Emergency;

        var controllable = Fans.Count(f => f.CanControl);
        StatusText = $"{controllable} of {Fans.Count} fans controllable · {Temps.Count} sensors · loop {snap.TickMs:0.0} ms every {Engine.PollMs} ms · {ActivePresetLabel}";
    }

    // ------------------------------------------------------------------ settings & presets

    private string? _activePreset;
    public string? ActivePreset
    {
        get => _activePreset;
        private set
        {
            if (!Set(ref _activePreset, value)) return;
            OnPropertyChanged(nameof(ActivePresetLabel));
            OnPropertyChanged(nameof(ActiveUserPreset));
        }
    }

    public string ActivePresetLabel => ActivePreset ?? "Custom";

    /// <summary>Bound to the toolbar's "My Presets" pop-up; null while a built-in or custom setting is active.</summary>
    public UserPreset? ActiveUserPreset
    {
        get => UserPresets.FirstOrDefault(p => p.Name == ActivePreset);
        set { if (value != null && value.Name != ActivePreset) ApplyPreset(value.Name); }
    }

    /// <summary>Called by fan view models after a user/AI edit.</summary>
    public void OnSettingsEdited()
    {
        ActivePreset = null;
        PublishSettings();
        ScheduleSave();
    }

    public void PublishSettings()
    {
        Engine.Settings = Fans.Where(f => f.CanControl).ToDictionary(f => f.Id, f => f.Settings.Clone());
        Engine.Poke();
    }

    public void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveNow()
    {
        _saveTimer.Stop();
        Config.Channels = Fans.Where(f => f.CanControl).ToDictionary(f => f.Id, f => f.Settings.Clone());
        Config.ActivePreset = ActivePreset;
        Config.Presets = UserPresets.ToList();
        try { Config.Save(); } catch { /* disk full / AV lock: try again on the next change */ }
    }

    public bool ApplyPreset(string name, bool save = true)
    {
        Dictionary<string, ChannelSettings> map;
        string canonical;
        if (Presets.IsBuiltIn(name))
        {
            canonical = Presets.BuiltIn.First(b => b.Equals(name, StringComparison.OrdinalIgnoreCase));
            map = Presets.Build(canonical, Engine.Hardware.Channels, CpuTempId, GpuTempId);
        }
        else
        {
            var user = UserPresets.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (user == null) return false;
            canonical = user.Name;
            map = user.Channels;
        }
        foreach (var f in Fans.Where(f => f.CanControl))
            f.Load(map.TryGetValue(f.Id, out var s) ? s : new ChannelSettings { Mode = FanModes.Auto });
        ActivePreset = canonical;
        PublishSettings();
        if (save) ScheduleSave();
        return true;
    }

    public UserPreset SaveCurrentAsPreset(string name, string? description = null)
    {
        name = name.Trim();
        if (Presets.IsBuiltIn(name)) throw new InvalidOperationException($"'{name}' is a built-in preset name.");
        var preset = new UserPreset
        {
            Name = name,
            Description = description,
            Channels = Fans.Where(f => f.CanControl).ToDictionary(f => f.Id, f => f.Settings.Clone()),
        };
        AddOrReplacePreset(preset);
        ActivePreset = name;
        SaveNow();
        return preset;
    }

    public void AddOrReplacePreset(UserPreset preset)
    {
        var existing = UserPresets.FirstOrDefault(p => p.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase));
        if (existing != null) UserPresets[UserPresets.IndexOf(existing)] = preset;
        else UserPresets.Add(preset);
        OnPropertyChanged(nameof(ActiveUserPreset));
        ScheduleSave();
    }

    public bool DeletePreset(string name)
    {
        var p = UserPresets.FirstOrDefault(u => u.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (p == null) return false;
        UserPresets.Remove(p);
        if (ActivePreset == p.Name) ActivePreset = null;
        OnPropertyChanged(nameof(ActiveUserPreset));
        SaveNow();
        return true;
    }

    private void CopyCurveToAll(FanViewModel source)
    {
        foreach (var f in Fans.Where(f => f != source && f.CanControl && f.Kind is ChannelKind.System or ChannelKind.Cpu))
            f.Load(source.Settings);
        OnSettingsEdited();
    }

    // ------------------------------------------------------------------ sheets

    private object? _sheet;
    /// <summary>The sheet currently dropped over the window (TextSheet or a NoisePrompt rating), or null.</summary>
    public object? Sheet { get => _sheet; set => Set(ref _sheet, value); }

    public async Task<string?> AskText(string title, string message, string confirm, string initial = "")
    {
        var sheet = new TextSheet { Title = title, Message = message, ConfirmLabel = confirm, Input = initial };
        Sheet = sheet;
        var result = await sheet.Result.Task;
        if (Sheet == sheet) Sheet = Labs.PendingRatingSheet;
        return result;
    }

    private async Task SavePresetInteractive()
    {
        var name = await AskText("Save Preset", "Save the current fan settings as a preset you can switch to from the toolbar or the tray.",
            "Save", ActivePreset is { } a && !Presets.IsBuiltIn(a) ? a : "My Preset");
        if (string.IsNullOrWhiteSpace(name)) return;
        try { SaveCurrentAsPreset(name); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Snowfall"); }
    }

    // ------------------------------------------------------------------ banner

    private string? _bannerText, _bannerActionLabel;
    private Action? _bannerAction;
    public string? BannerText { get => _bannerText; set => Set(ref _bannerText, value); }
    public string? BannerActionLabel { get => _bannerActionLabel; set => Set(ref _bannerActionLabel, value); }

    private void SetupBanner(string? overrideText)
    {
        if (overrideText != null)
        {
            BannerText = overrideText;
            if (IsDemo && !SystemInfo.IsAdmin())
            {
                BannerActionLabel = "Restart as Administrator";
                _bannerAction = () => { if (SystemInfo.RelaunchElevated("--elevated")) ((App)Application.Current).Quit(); };
            }
            else if (!LhmBackend.PawnIoInstalled() && !IsDemo)
            {
                BannerActionLabel = "Get PawnIO";
                _bannerAction = () => SystemInfo.OpenUrl("https://pawnio.eu/");
            }
            return;
        }
        var msi = SystemInfo.RunningMsiTools();
        if (msi.Count > 0 && !IsDemo)
        {
            BannerText = "MSI Center is running and may override Snowfall's fan speeds. Quit MSI Center (or uninstall its fan feature) for reliable control.";
        }
    }
}
