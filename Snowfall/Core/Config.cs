using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Snowfall.Core;

public sealed class CurvePoint
{
    public double T { get; set; }
    public double P { get; set; }

    public CurvePoint() { }
    public CurvePoint(double t, double p) { T = t; P = p; }
}

public static class FanModes
{
    public const string Auto = "Auto";
    public const string Fixed = "Fixed";
    public const string Curve = "Curve";
}

/// <summary>Per-fan settings. The engine thread reads these; the UI replaces <see cref="Points"/> wholesale instead of mutating it.</summary>
public sealed class ChannelSettings
{
    public string Mode { get; set; } = FanModes.Auto;
    public double FixedPercent { get; set; } = 50;
    public string? TempSourceId { get; set; }
    public List<CurvePoint> Points { get; set; } = new();
    public double Hysteresis { get; set; } = 2;
    public double RampUp { get; set; } = 20;   // % per second
    public double RampDown { get; set; } = 8;  // % per second

    public ChannelSettings Clone() => new()
    {
        Mode = Mode,
        FixedPercent = FixedPercent,
        TempSourceId = TempSourceId,
        Points = Points.Select(p => new CurvePoint(p.T, p.P)).ToList(),
        Hysteresis = Hysteresis,
        RampUp = RampUp,
        RampDown = RampDown,
    };
}

public sealed class UserPreset
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public Dictionary<string, ChannelSettings> Channels { get; set; } = new();
}

public sealed class RgbSettings
{
    public string Backend { get; set; } = "OpenRGB";   // OpenRGB | None
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 6742;
    public string Effect { get; set; } = "Static";     // Static | Breathing | Spectrum | Wave | Temperature | Off
    public string Color { get; set; } = "#2F8CFF";
    public string Color2 { get; set; } = "#FF3B6B";
    public double Speed { get; set; } = 50;            // 0..100
    public double Brightness { get; set; } = 100;      // 0..100
    public List<string> DisabledDevices { get; set; } = new();

    // Keys below are "device/zone" (see RgbZoneInfo.Key). The RGB thread reads these while the UI edits them,
    // so they are copy-on-write: replace the dictionary/list, never mutate it in place.

    /// <summary>LEDs per fan ring for the LED editor layout; 0 = draw the zone as a strip.</summary>
    public Dictionary<string, int> LedsPerFan { get; set; } = new();
    /// <summary>One hex colour per LED for the Per-LED effect.</summary>
    public Dictionary<string, List<string>> LedColors { get; set; } = new();
    /// <summary>Colour correction per zone; "*" applies to zones without their own entry.</summary>
    public Dictionary<string, ColorCalibration> Calibration { get; set; } = new();
    /// <summary>Headers with nothing plugged in. Skipped when streaming to an MSI board, where each header costs ~90 ms a frame.</summary>
    public List<string> UnusedZones { get; set; } = new();
}

/// <summary>
/// Makes cheap ARGB LEDs match on-screen colours: per-channel gains fix the white point (most fans run blue-heavy),
/// gamma maps sRGB values onto the LEDs' linear brightness so mixed colours (orange, pink, teal) stop washing out.
/// </summary>
public sealed class ColorCalibration
{
    public double Red { get; set; } = 1;    // 0..1
    public double Green { get; set; } = 1;
    public double Blue { get; set; } = 1;
    public double Gamma { get; set; } = 1;  // 1 = raw values, ~2.2 = linearised

    [JsonIgnore] public bool IsIdentity =>Red == 1 && Green == 1 && Blue == 1 && Gamma == 1;
    public ColorCalibration Clone() => (ColorCalibration)MemberwiseClone();
}

public sealed class AppConfig
{
    public Dictionary<string, ChannelSettings> Channels { get; set; } = new();
    public Dictionary<string, string> FanNames { get; set; } = new();
    public List<UserPreset> Presets { get; set; } = new();
    // Always written, even null (= custom settings): omitted, it would reload as "Balanced".
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? ActivePreset { get; set; } = "Balanced";
    public RgbSettings Rgb { get; set; } = new();
    public bool MinimizeToTray { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public int PollMs { get; set; } = 500;
    public double EmergencyTemp { get; set; } = 92;
    public string AssistantModel { get; set; } = "claude-sonnet-5-5"; // newest Sonnet

    [JsonIgnore] public static string Dir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Snowfall");

    private static string FilePath => Path.Combine(Dir, "config.json");

    /// <summary>Demo/snapshot runs never write the real config or lab results.</summary>
    [JsonIgnore] public static bool Demo { get; private set; }
    public void MarkDemo() => Demo = true;

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json) ?? new AppConfig();
        }
        catch
        {
            // A corrupt config should never stop the fans from being controlled; start fresh.
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
        }
        return new AppConfig();
    }

    private readonly object _saveLock = new();

    public void Save()
    {
        if (Demo) return;
        lock (_saveLock)
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, FilePath, true);
        }
    }
}
