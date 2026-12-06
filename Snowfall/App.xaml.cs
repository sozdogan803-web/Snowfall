using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Snowfall.Core;
using Snowfall.ViewModels;

namespace Snowfall;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _showSignal;
    private IHardwareBackend? _hw;
    private FanEngine? _engine;
    private StressTester? _stress;
    private TrayIcon? _tray;
    private bool _quitting;

    public MainViewModel? Vm { get; private set; }
    public MainWindow? Window { get; private set; }

    private const string MutexName = @"Local\Snowfall.SingleInstance";
    private const string ShowEventName = @"Local\Snowfall.Show";
    private const string QuitEventName = @"Local\Snowfall.Quit";

    /// <summary>Lets the installer and uninstaller (installer\Snowfall.iss sets this event) close a running Snowfall
    /// properly, so the fans go back to BIOS control instead of staying at the speed they had when it was killed.</summary>
    private void ListenForQuit()
    {
        var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        new Thread(() => { if (quit.WaitOne()) Dispatcher.BeginInvoke(Quit); }) { IsBackground = true, Name = "Snowfall quit-signal" }.Start();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args.Select(a => a.ToLowerInvariant()).ToList();
        string? Arg(string name) { var i = args.IndexOf(name); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null; }

        // Design tool: regenerate Assets\Snowfall.ico (+ a large PNG and a size preview) and exit.
        if (Arg("--make-icon") is { } ico)
        {
            Snowfall.Controls.Logo.WriteIco(ico);
            Snowfall.Controls.Logo.SavePng(Path.ChangeExtension(ico, ".png"), 512);
            Snowfall.Controls.Logo.SavePreview(Path.ChangeExtension(ico, ".preview.png"));
            Shutdown();
            return;
        }

        // Installer hook (the installer runs elevated): no window, no UAC relaunch, no single-instance handling.
        if (Arg("--autostart") is { } autostart)
        {
            Shutdown(autostart == "on" ? SystemInfo.SetAutostart(true) == null ? 0 : 1 : SystemInfo.RemoveAutostart() ? 0 : 1);
            return;
        }

        bool demo = args.Contains("--demo");
        bool tray = args.Contains("--tray");
        var snapshot = Arg("--snapshot");
        var page = Arg("--page");
        bool isSnapshot = snapshot != null;

        if (!isSnapshot)
        {
            _single = new Mutex(true, MutexName, out var first);
            if (!first)
            {
                // Bring the running instance to the front instead.
                try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
                Shutdown();
                return;
            }
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var t = new Thread(() =>
            {
                // The elevation relaunch below disposes the handle; then this thread just ends.
                try { while (_showSignal?.WaitOne() == true) Dispatcher.BeginInvoke(ShowMainWindow); }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true, Name = "Snowfall show-signal" };
            t.Start();
        }

        // Fan control needs admin: relaunch elevated (UAC) unless running the demo/snapshot.
        string? banner = null;
        if (!demo && !isSnapshot && !SystemInfo.IsAdmin())
        {
            if (!args.Contains("--elevated"))
            {
                _single?.ReleaseMutex();
                _single?.Dispose();
                _single = null;
                _showSignal?.Dispose();
                _showSignal = null;
                if (SystemInfo.RelaunchElevated(string.Join(" ", e.Args.Append("--elevated"))))
                {
                    Shutdown();
                    return;
                }
                _single = new Mutex(true, MutexName, out _);
            }
            demo = true;
            banner = "Snowfall isn't running as administrator, so it can't reach the fan controller. Showing simulated hardware.";
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            Log("UI", ex.Exception);
            ex.Handled = true;
            if (!_quitting) MessageBox.Show(ex.Exception.Message, "Snowfall", MessageBoxButton.OK, MessageBoxImage.Warning);
            // Failed before the window existed: nothing left to show, so don't linger invisibly (ShutdownMode is explicit).
            // The engine may already be running and would re-apply manual speeds, so stop it rather than just restoring.
            if (Window == null) { try { if (_engine != null) _engine.Dispose(); else _hw?.RestoreDefaults(); } catch { } Shutdown(1); }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            Log("Fatal", ex.ExceptionObject as Exception);
            try { _hw?.RestoreDefaults(); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log("Task", ex.Exception); ex.SetObserved(); };
        if (!isSnapshot) ListenForQuit();

        // ---- hardware
        _stress = new StressTester { Simulated = demo || isSnapshot };
        if (!demo && !isSnapshot)
        {
            try
            {
                _hw = new LhmBackend();
                if (!_hw.Channels.Any(c => c.CanControl))
                    banner = LhmBackend.PawnIoInstalled()
                        ? "No controllable fan headers were found. Make sure MSI Center isn't holding the fan controller, then restart Snowfall."
                        : "The fan controller can't be reached because the PawnIO driver isn't installed. Install it, then restart Snowfall.";
            }
            catch (Exception ex)
            {
                Log("Hardware", ex);
                _hw = null;
                banner = "Couldn't open the hardware monitor (" + ex.Message + "). Showing simulated hardware.";
            }
        }
        _hw ??= new SimBackend(() => (_stress.CpuRunning, _stress.GpuRunning));
        if (isSnapshot) banner = null;

        _engine = new FanEngine(_hw);
        var config = AppConfig.Load();
        if (demo || isSnapshot) config = WithDemoDefaults(config, isSnapshot);

        Vm = new MainViewModel(config, _engine, _stress, banner);
        _engine.Start();
        if (isSnapshot) Vm.Lighting.Service.Offline = true;
        Vm.Lighting.Start();

        Window = new MainWindow { DataContext = Vm };
        if (page != null) Vm.Navigate(page);

        if (isSnapshot)
        {
            if (page == "assistant") Vm.Assistant.SeedDemo();
            if (page == "labs") SeedDemoLabs();
            if (page == "lighting") Vm.Lighting.SeedDemo();
            Window.Width = 1180;
            Window.Height = page == "lighting" ? 1400 : 760; // long page
            Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Window.Left = -4000; // off-screen
            Window.Top = 0;
            Window.ShowActivated = false;
            Window.Show();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    if (args.Contains("--scroll-end")) ScrollToEnd(Window);
                    SaveSnapshot(Window, snapshot!);
                }
                catch (Exception ex) { Log("Snapshot", ex); }
                Quit();
            };
            timer.Start();
            return;
        }

        _tray = new TrayIcon(this);
        if (!tray) Window.Show();
        if (!demo) _ = Task.Run(SystemInfo.RepairAutostart);
    }

    /// <summary>The demo never touches the user's real config file.</summary>
    private static AppConfig WithDemoDefaults(AppConfig real, bool snapshot)
    {
        var c = new AppConfig
        {
            Rgb = snapshot ? new RgbSettings { Backend = "None", Effect = "Spectrum" } : real.Rgb,
            AssistantModel = real.AssistantModel,
            PollMs = real.PollMs,
            EmergencyTemp = real.EmergencyTemp,
            MinimizeToTray = real.MinimizeToTray,
            FanNames = new() { ["/sim/sio/control/2"] = "Front Intake", ["/sim/sio/control/3"] = "Rear Exhaust" },
        };
        c.Presets.Add(new UserPreset { Name = "Desk Silent", Description = "Browsing and office work" });
        c.Presets.Add(new UserPreset { Name = "Gaming", Description = "Quiet until the CPU warms up" });
        c.MarkDemo();
        return c;
    }

    /// <summary>Plausible lab results for screenshots only (never saved).</summary>
    private void SeedDemoLabs()
    {
        var labs = Vm!.Labs;
        var steps = new[] { (30.0, 840.0, 88.6, 76.0), (45, 1120, 85.1, 72.4), (60, 1390, 82.3, 69.8), (80, 1720, 79.6, 67.1), (100, 2010, 78.2, 65.9) };
        labs.Runner.Store.Thermal = new ThermalResult
        {
            When = DateTime.Now.AddHours(-2), Load = "both", SecondsPerStep = 90, IdleCpu = 41, Completed = true,
            Steps = steps.Select(s => new ThermalStep
            {
                FanPercent = s.Item1, FanRpm = new() { ["sys1"] = s.Item2 },
                CpuAvg = s.Item3, CpuMax = s.Item3 + 1.4, GpuAvg = s.Item4, GpuMax = s.Item4 + 2, Throttled = s.Item3 >= 88,
            }).ToList(),
        };
        var ratings = new[] { (20.0, 560.0, 0), (30, 840, 1), (40, 1010, 2), (50, 1200, 3), (60, 1390, 4), (70, 1560, 6), (85, 1840, 8), (100, 2010, 10) };
        labs.Runner.Store.Noise = new NoiseResult
        {
            When = DateTime.Now.AddHours(-1), Completed = true,
            Samples = ratings.Select(r => new NoiseSample { Percent = r.Item1, Rpm = r.Item2, Rating = r.Item3 }).ToList(),
        };
        labs.LoadResults();
    }

    private static void ScrollToEnd(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.ScrollViewer sv && sv.ScrollableHeight > 0) sv.ScrollToEnd();
            ScrollToEnd(child);
        }
    }

    private static void SaveSnapshot(Window w, string path)
    {
        w.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(w);
        var root = (FrameworkElement)w.Content;
        var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    public void ShowMainWindow()
    {
        if (Window == null) return;
        if (!Window.IsVisible) Window.Show();
        if (Window.WindowState == WindowState.Minimized) Window.WindowState = WindowState.Normal;
        Window.Activate();
    }

    /// <summary>Closing the window hides it to the tray when enabled; otherwise quits.</summary>
    public bool IsQuitting => _quitting;
    public bool ShouldHideOnClose => !_quitting && Vm?.Config.MinimizeToTray == true && _tray != null;

    public void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        try { Vm?.SaveNow(); } catch { }
        try { Vm?.Labs.Runner.Cancel(); } catch { }
        try { _stress?.StopAll(); } catch { }
        try { Vm?.Assistant.Service.Dispose(); Vm?.Assistant.Mcp.Dispose(); } catch { }
        try { Vm?.Lighting.Dispose(); } catch { }
        // The engine hands every fan back to BIOS control and disposes the hardware itself.
        try { if (_engine != null) _engine.Dispose(); else _hw?.Dispose(); } catch { }
        _tray?.Dispose();
        try { Window?.Close(); } catch { }
        try { _single?.ReleaseMutex(); } catch { }
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Quit();
        base.OnSessionEnding(e);
    }

    public static void Log(string where, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppConfig.Dir);
            File.AppendAllText(Path.Combine(AppConfig.Dir, "snowfall.log"), $"{DateTime.Now:s} [{where}] {ex}\r\n");
        }
        catch { }
    }
}
