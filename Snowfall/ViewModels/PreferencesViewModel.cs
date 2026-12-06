using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using Snowfall.Ai;
using Snowfall.Core;

namespace Snowfall.ViewModels;

public sealed class PreferencesViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private AppConfig Config => _main.Config;

    public static string[] Models { get; } = { "claude-sonnet-5-5", "sonnet", "claude-opus-5-5", "claude-haiku-5-5" };
    public static int[] PollRates { get; } = { 250, 500, 1000, 2000 };

    public ICommand OpenFolderCommand { get; }
    public ICommand RestartElevatedCommand { get; }
    public ICommand GetPawnIoCommand { get; }
    public ICommand GetOpenRgbCommand { get; }
    public ICommand GetClaudeCommand { get; }

    public PreferencesViewModel(MainViewModel main)
    {
        _main = main;
        OpenFolderCommand = new RelayCommand(() =>
        {
            System.IO.Directory.CreateDirectory(AppConfig.Dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppConfig.Dir}\"") { UseShellExecute = true });
        });
        RestartElevatedCommand = new RelayCommand(() =>
        {
            if (SystemInfo.RelaunchElevated("--elevated")) ((App)Application.Current).Quit();
        }, () => !IsAdmin);
        GetPawnIoCommand = new RelayCommand(() => SystemInfo.OpenUrl("https://pawnio.eu/"));
        GetOpenRgbCommand = new RelayCommand(() => SystemInfo.OpenUrl("https://openrgb.org/"));
        GetClaudeCommand = new RelayCommand(() => SystemInfo.OpenUrl("https://claude.com/claude-code"));
        _ = RefreshAutostartAsync();
    }

    public bool IsAdmin { get; } = SystemInfo.IsAdmin();
    public bool PawnIo { get; } = LhmBackend.PawnIoInstalled();
    public string Backend => _main.HardwareDescription;
    public string AdminText => IsAdmin ? "Yes" : "No — fan control needs administrator rights";
    public string PawnIoText => PawnIo ? "Installed" : "Not found — needed to talk to the NCT6687D fan controller";
    public string ClaudeText => AssistantService.FindClaude() is { } p ? p : "Not found — install Claude Code and sign in once";
    public string MsiText
    {
        get
        {
            var running = SystemInfo.RunningMsiTools();
            return running.Count == 0 ? "Not running" : "Running (" + string.Join(", ", running) + ") — may override fan speeds";
        }
    }

    private bool _autostart;
    private string? _autostartError;
    public bool StartWithWindows
    {
        get => _autostart;
        set
        {
            if (value == _autostart) return;
            var err = SystemInfo.SetAutostart(value);
            AutostartError = err;
            if (err == null)
            {
                _autostart = value;
                Config.StartWithWindows = value;
                _main.ScheduleSave();
            }
            OnPropertyChanged();
        }
    }
    public string? AutostartError { get => _autostartError; private set => Set(ref _autostartError, value); }

    private async Task RefreshAutostartAsync()
    {
        var on = await Task.Run(SystemInfo.AutostartEnabled);
        _autostart = on;
        OnPropertyChanged(nameof(StartWithWindows));
    }

    public bool MinimizeToTray
    {
        get => Config.MinimizeToTray;
        set { Config.MinimizeToTray = value; OnPropertyChanged(); _main.ScheduleSave(); }
    }

    public int PollMs
    {
        get => Config.PollMs;
        set
        {
            Config.PollMs = Math.Clamp(value, 100, 5000);
            _main.Engine.PollMs = Config.PollMs;
            OnPropertyChanged();
            _main.ScheduleSave();
        }
    }

    public double EmergencyTemp
    {
        get => Config.EmergencyTemp;
        set
        {
            Config.EmergencyTemp = Math.Round(Math.Clamp(value, 80, 100));
            _main.Engine.EmergencyTemp = Config.EmergencyTemp;
            OnPropertyChanged();
            _main.ScheduleSave();
        }
    }

    public string AssistantModel
    {
        get => Config.AssistantModel;
        set
        {
            var v = string.IsNullOrWhiteSpace(value) ? "claude-sonnet-5-5" : value.Trim();
            Config.AssistantModel = v;
            _main.Assistant.SetModel(v);
            OnPropertyChanged();
            _main.ScheduleSave();
        }
    }
}
