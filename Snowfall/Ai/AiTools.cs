using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Snowfall.Core;
using Snowfall.ViewModels;

namespace Snowfall.Ai;

/// <summary>The tools Claude can call. Every call is marshalled onto the UI thread, so it behaves exactly like a click.</summary>
public sealed class AiTools : IToolHost
{
    private readonly MainViewModel _main;
    public AiTools(MainViewModel main) { _main = main; }

    // ------------------------------------------------------------------ schema helpers

    private static JsonObject Obj(params (string name, JsonObject schema, bool required)[] props)
    {
        var p = new JsonObject();
        var req = new JsonArray();
        foreach (var (name, schema, required) in props)
        {
            p[name] = schema;
            if (required) req.Add(name);
        }
        var o = new JsonObject { ["type"] = "object", ["properties"] = p, ["additionalProperties"] = false };
        if (req.Count > 0) o["required"] = req;
        return o;
    }

    private static JsonObject Str(string desc, params string[] options)
    {
        var o = new JsonObject { ["type"] = "string", ["description"] = desc };
        if (options.Length > 0) o["enum"] = new JsonArray(options.Select(x => (JsonNode)x!).ToArray());
        return o;
    }

    private static JsonObject Num(string desc, double? min = null, double? max = null)
    {
        var o = new JsonObject { ["type"] = "number", ["description"] = desc };
        if (min != null) o["minimum"] = min;
        if (max != null) o["maximum"] = max;
        return o;
    }

    private static JsonObject Bool(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
    private static JsonObject Arr(string desc, JsonObject items) => new() { ["type"] = "array", ["description"] = desc, ["items"] = items };

    // A property, not a field: a JsonNode can only have one parent, and several tools use this schema.
    private static JsonObject FanIds => Arr(
        "Fan ids from get_status, or the groups \"all\", \"all-case\" (CPU + system fans), \"system\", \"cpu\", \"pump\", \"gpu\".",
        new JsonObject { ["type"] = "string" });

    public IReadOnlyList<ToolDef> Tools { get; } = new List<ToolDef>
    {
        new("get_status",
            "Live snapshot: every fan (id, name, kind, mode, RPM, duty %, curve, temperature source), every temperature sensor, CPU/GPU load, active preset, saved presets, lighting and lab state.",
            Obj()),
        new("set_fan_mode",
            "Switch fans between Auto (BIOS/GPU firmware control), Fixed (constant duty) and Curve (follow a temperature curve). Pumps never go below 40% fixed.",
            Obj(("fan_ids", FanIds, true), ("mode", Str("Fan mode", "Auto", "Fixed", "Curve"), true),
                ("fixed_percent", Num("Duty for Fixed mode", 0, 100), false))),
        new("set_fan_curve",
            "Set a temperature→duty curve and switch the fans to Curve mode. Points are linearly interpolated; below the first point the first duty is used, above the last the last duty. Pump duties are raised to at least 40%.",
            Obj(("fan_ids", FanIds, true),
                ("points", Arr("2–8 points", Obj(("t", Num("Temperature °C", 0, 110), true), ("p", Num("Duty %", 0, 100), true))), true),
                ("temp_source", Str("Temperature sensor id or name from get_status. Defaults to CPU Tctl (GPU core for GPU fans)."), false),
                ("hysteresis", Num("°C the temperature must fall before the fan slows down (default 2–3)", 0, 10), false),
                ("ramp_up", Num("Max duty increase per second in % (default 20)", 1, 100), false),
                ("ramp_down", Num("Max duty decrease per second in % (default 8)", 1, 100), false))),
        new("apply_preset",
            "Apply a built-in preset (Silent, Balanced, Performance, Full Speed) or a saved user preset by name.",
            Obj(("name", Str("Preset name"), true))),
        new("save_preset",
            "Save the CURRENT fan settings of all fans as a named user preset (shown in the toolbar and tray). Configure the fans first, then save. Overwrites a user preset with the same name.",
            Obj(("name", Str("Preset name, e.g. 'Desk Silent'"), true), ("description", Str("One sentence: what it is for"), false))),
        new("delete_preset", "Delete a saved user preset.", Obj(("name", Str("Preset name"), true))),
        new("rename_fan", "Give a fan header a friendly name (e.g. 'Front intake').",
            Obj(("fan_id", Str("Fan id"), true), ("name", Str("New name; empty restores the default"), true))),
        new("run_thermal_lab",
            "Start the Thermal Lab: runs a full CPU and/or GPU stress test while holding the target fans at each duty step (highest first) and records sustained temperatures. Pumps are held at 100%. Aborts a step if the CPU reaches 90 °C or GPU 87 °C. Returns immediately; you will get an automatic message when it finishes. ASK THE USER FIRST — it is hot and loud and takes steps × seconds.",
            Obj(("fan_percents", Arr("Duty steps, e.g. [100, 80, 60, 45, 30]", new JsonObject { ["type"] = "number" }), true),
                ("seconds_per_step", Num("Seconds per step; 60–120 gives a good steady state", 20, 900), false),
                ("load", Str("What to stress", "cpu", "gpu", "both"), false),
                ("fan_ids", FanIds, false))),
        new("run_noise_lab",
            "Start the Noise Lab: steps the fans through the given duties (lowest first) and asks the user to rate the loudness 0–10 at each step in an on-screen sheet. Returns immediately; you get an automatic message when it finishes. ASK THE USER FIRST and tell them to listen at their usual seat.",
            Obj(("fan_percents", Arr("Duty steps, e.g. [20, 30, 40, 50, 60, 70, 85, 100]", new JsonObject { ["type"] = "number" }), true),
                ("per_fan", Bool("Rate each fan separately (others held at the lowest step) instead of all together"), false),
                ("fan_ids", FanIds, false))),
        new("rate_noise",
            "Submit the user's loudness rating (0 = inaudible, 2 whisper, 4 audible, 6 noticeable, 8 loud, 10 jet engine) for the Noise Lab step that is waiting — use when the user tells you the rating in chat.",
            Obj(("rating", Num("0–10", 0, 10), true))),
        new("get_lab_status", "Progress of a running lab.", Obj()),
        new("get_lab_results", "Latest Thermal Lab and Noise Lab results (also available after restarts).", Obj()),
        new("stop_lab", "Stop the running lab and stress test, restoring normal fan control.", Obj()),
        new("set_lighting",
            "Change RGB lighting. backend 'openrgb' drives LEDs through the OpenRGB SDK server; 'none' leaves lighting to MSI Mystic Light. Colors are hex like #2F8CFF. Effect 'Temperature' colours the LEDs by CPU temperature.",
            Obj(("backend", Str("Lighting backend", "openrgb", "none"), false),
                ("effect", Str("Effect. Per-LED shows the colours set with set_led_colors. On MSI boards Breathing, Wave, Colour ring, Flame, Meteor, Lightning and their Rainbow versions run on the board's own controller (perfectly smooth); the rest stream at ~10 fps", LightingViewModel.Effects), false),
                ("color", Str("Primary color hex"), false), ("color2", Str("Secondary color hex (Gradient)"), false),
                ("speed", Num("Animation speed", 0, 100), false), ("brightness", Num("Brightness", 0, 100), false))),
        new("get_lighting_layout",
            "RGB zones (one per ARGB header etc.) with LED counts, fan-ring layout, per-LED colours and colour calibration.",
            Obj()),
        new("set_led_colors",
            "Set individual LED colours in one zone and switch to the Per-LED effect. LED 0 is the first LED on the header; with a fan layout, LEDs leds_per_fan*k … are fan k+1, going clockwise from the top.",
            Obj(("zone", Str("Zone name or key from get_lighting_layout, e.g. 'JARGB 1'"), true),
                ("colors", Arr("Hex colours, applied from LED `start` onward; if shorter than the zone and repeat is true, the pattern repeats", new JsonObject { ["type"] = "string" }), false),
                ("start", Num("First LED index (default 0)", 0, 1000), false),
                ("repeat", Bool("Repeat `colors` to fill the rest of the zone (default false)"), false),
                ("fill", Str("Fill the whole zone with this hex colour first"), false),
                ("leds_per_fan", Num("Set the editor layout: LEDs per fan ring (0 = strip)", 0, 240), false))),
        new("set_color_calibration",
            "Colour-correct LEDs so they match on-screen colours. Gains (0–100 %) scale each channel to fix the white point (cheap ARGB fans usually run blue/green heavy, so lower those). Gamma (1 = raw, ~2.2 = sRGB-like) stops mixed colours such as orange, pink and teal from washing out toward white. Applies to zone, or '*' for every zone without its own entry.",
            Obj(("zone", Str("Zone name/key, or '*' for all zones (default '*')"), false),
                ("red", Num("Red gain %", 0, 100), false), ("green", Num("Green gain %", 0, 100), false), ("blue", Num("Blue gain %", 0, 100), false),
                ("gamma", Num("Gamma", 0.5, 3), false),
                ("reset", Bool("Remove this zone's calibration first"), false))),
        new("show_test_color",
            "Show one solid colour on the LEDs (calibrated, at the current brightness) and the same colour as a big swatch on the Lighting page, so the user can photograph fans and screen together for calibration. 'off' returns to the normal effect.",
            Obj(("color", Str("Hex colour, or 'off'"), true),
                ("zone", Str("Only light this zone (others dark); default all zones"), false))),
        new("navigate", "Show a page of the app to the user.",
            Obj(("page", Str("Page", "overview", "sensors", "lighting", "labs", "assistant", "preferences", "fan"), true),
                ("fan_id", Str("For page 'fan'"), false))),
    };

    // ------------------------------------------------------------------ dispatch

    private static string QuitSoon()
    {
        _ = Task.Delay(500).ContinueWith(_ => Application.Current.Dispatcher.Invoke(((App)Application.Current).Quit));
        return "Quitting.";
    }

    public Task<string> CallAsync(string name, JsonElement args) =>
        Application.Current.Dispatcher.InvokeAsync(() => Call(name, args)).Task;

    private string Call(string name, JsonElement a) => name switch
    {
        "get_status" => Status(),
        "set_fan_mode" => SetFanMode(a),
        "set_fan_curve" => SetFanCurve(a),
        "apply_preset" => _main.ApplyPreset(S(a, "name")!) ? $"Applied preset {_main.ActivePreset}." : throw new ArgumentException("No preset with that name."),
        "save_preset" => SavePreset(a),
        "delete_preset" => _main.DeletePreset(S(a, "name")!) ? "Deleted." : throw new ArgumentException("No user preset with that name (built-ins can't be deleted)."),
        "rename_fan" => RenameFan(a),
        "run_thermal_lab" => RunThermal(a),
        "run_noise_lab" => RunNoise(a),
        "rate_noise" => _main.Labs.SubmitRating((int)Math.Round(N(a, "rating") ?? 0))
            ? "Rating recorded; the lab moves on to the next step." : throw new InvalidOperationException("No Noise Lab step is waiting for a rating."),
        "get_lab_status" => LabStatus(),
        "get_lab_results" => JsonSerializer.Serialize(_main.Labs.Runner.Store, AppConfig.Json),
        "stop_lab" => StopLab(),
        "set_lighting" => SetLighting(a),
        "get_lighting_layout" => LightingLayout(),
        "set_led_colors" => SetLedColors(a),
        "set_color_calibration" => SetCalibration(a),
        "show_test_color" => ShowTestColor(a),
        "navigate" => Navigate(a),
        // Unlisted on purpose: only the Claude Code hook script calls it, the assistant shouldn't.
        "claude_signal" => _main.Lighting.ClaudeSignal(S(a, "state") ?? ""),
        // Unlisted too: lets Claude Code redeploy builds. Delayed so this reply gets out before the MCP server shuts down.
        "quit_app" => QuitSoon(),
        _ => throw new ArgumentException("Unknown tool " + name),
    };

    private static string? S(JsonElement a, string p) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? N(JsonElement a, string p) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble()
        : a.ValueKind == JsonValueKind.Object && a.TryGetProperty(p, out var w) && w.ValueKind == JsonValueKind.String && double.TryParse(w.GetString(), out var d) ? d : null;

    private static bool? B(JsonElement a, string p) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(p, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static List<string>? L(JsonElement a, string p)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty(p, out var v)) return null;
        if (v.ValueKind == JsonValueKind.String) return new List<string> { v.GetString()! };
        if (v.ValueKind != JsonValueKind.Array) return null;
        return v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.GetRawText()).ToList();
    }

    private List<FanViewModel> ResolveFans(List<string>? ids, bool controllableOnly = true)
    {
        if (ids == null || ids.Count == 0) throw new ArgumentException("fan_ids is required.");
        var result = new List<FanViewModel>();
        foreach (var raw in ids)
        {
            var id = raw.Trim();
            IEnumerable<FanViewModel> match = id.ToLowerInvariant() switch
            {
                "all" => _main.Fans,
                "all-case" or "case" => _main.Fans.Where(f => f.Kind is ChannelKind.Cpu or ChannelKind.System),
                "system" => _main.Fans.Where(f => f.Kind == ChannelKind.System),
                "cpu" => _main.Fans.Where(f => f.Kind == ChannelKind.Cpu),
                "pump" => _main.Fans.Where(f => f.Kind == ChannelKind.Pump),
                "gpu" => _main.Fans.Where(f => f.Kind == ChannelKind.Gpu),
                _ => _main.Fans.Where(f => f.Id == id || f.Name.Equals(id, StringComparison.OrdinalIgnoreCase)),
            };
            var list = match.ToList();
            if (list.Count == 0) throw new ArgumentException($"No fan matches '{id}'. Use ids from get_status.");
            result.AddRange(list);
        }
        result = result.Distinct().ToList();
        if (controllableOnly) result = result.Where(f => f.CanControl).ToList();
        if (result.Count == 0) throw new InvalidOperationException("None of those fans can be controlled on this system.");
        return result;
    }

    private TempViewModel? ResolveTemp(string? idOrName) =>
        idOrName == null ? null
        : _main.Temps.FirstOrDefault(t => t.Id == idOrName)
          ?? _main.Temps.FirstOrDefault(t => t.Name.Equals(idOrName, StringComparison.OrdinalIgnoreCase))
          ?? _main.Temps.FirstOrDefault(t => t.Name.Contains(idOrName, StringComparison.OrdinalIgnoreCase))
          ?? throw new ArgumentException($"No temperature sensor matches '{idOrName}'.");

    // ------------------------------------------------------------------ tools

    private string Status()
    {
        var snap = _main.Engine.Last;
        var o = new JsonObject
        {
            ["hardware"] = _main.HardwareDescription,
            ["demo_mode"] = _main.IsDemo,
            ["active_preset"] = _main.ActivePreset ?? "(custom)",
            ["builtin_presets"] = new JsonArray(Presets.BuiltIn.Select(p => (JsonNode)p!).ToArray()),
            ["user_presets"] = new JsonArray(_main.UserPresets.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["description"] = p.Description }).ToArray()),
            ["emergency_override"] = _main.Emergency,
            ["emergency_temp_c"] = _main.Engine.EmergencyTemp,
            ["cpu_load_pct"] = Math.Round(_main.CpuLoadValue),
            ["gpu_load_pct"] = Math.Round(_main.GpuLoadValue),
        };
        var fans = new JsonArray();
        foreach (var f in _main.Fans)
        {
            var fo = new JsonObject
            {
                ["id"] = f.Id,
                ["name"] = f.Name,
                ["kind"] = f.Kind.ToString().ToLowerInvariant(),
                ["controllable"] = f.CanControl,
                ["mode"] = f.Mode,
                ["live_mode"] = f.LiveMode,
                ["rpm"] = f.Rpm is { } r ? Math.Round(r) : null,
                ["duty_pct"] = f.Percent is { } p ? Math.Round(p, 1) : null,
            };
            if (f.Mode == FanModes.Fixed) fo["fixed_percent"] = f.FixedPercent;
            if (f.Mode == FanModes.Curve)
            {
                fo["temp_source"] = f.TempSource?.Name ?? f.Settings.TempSourceId;
                fo["curve"] = new JsonArray(f.Points.Select(pt => (JsonNode)new JsonObject { ["t"] = pt.T, ["p"] = pt.P }).ToArray());
                fo["hysteresis"] = f.Hysteresis;
                fo["ramp_up"] = f.RampUp;
                fo["ramp_down"] = f.RampDown;
            }
            fans.Add(fo);
        }
        o["fans"] = fans;
        var temps = new JsonArray();
        foreach (var t in _main.Temps)
            temps.Add(new JsonObject
            {
                ["id"] = t.Id, ["name"] = t.Name,
                ["c"] = t.Value is { } v ? Math.Round(v, 1) : null,
                ["max_seen"] = t.Max is { } m ? Math.Round(m, 1) : null,
            });
        o["temperatures"] = temps;
        var rgb = _main.Config.Rgb;
        o["lighting"] = new JsonObject
        {
            ["backend"] = rgb.Backend, ["effect"] = rgb.Effect, ["color"] = rgb.Color, ["color2"] = rgb.Color2,
            ["speed"] = rgb.Speed, ["brightness"] = rgb.Brightness, ["status"] = _main.Lighting.Status,
        };
        o["lab"] = new JsonObject { ["state"] = _main.Labs.State, ["status"] = _main.Labs.Status };
        o["tick_ms"] = snap is null ? null : Math.Round(snap.TickMs, 2);
        return o.ToJsonString();
    }

    private string SetFanMode(JsonElement a)
    {
        var fans = ResolveFans(L(a, "fan_ids"));
        var mode = S(a, "mode") ?? throw new ArgumentException("mode is required.");
        mode = new[] { FanModes.Auto, FanModes.Fixed, FanModes.Curve }.FirstOrDefault(m => m.Equals(mode, StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException("mode must be Auto, Fixed or Curve.");
        var pct = N(a, "fixed_percent");
        foreach (var f in fans)
        {
            var s = f.Settings.Clone();
            s.Mode = mode;
            if (pct != null) s.FixedPercent = Math.Clamp(Math.Round(pct.Value), f.Kind == ChannelKind.Pump ? 40 : 0, 100);
            if (mode == FanModes.Curve && s.Points.Count < 2)
                s.Points = new() { new(30, 30), new(50, 40), new(65, 60), new(75, 80), new(85, 100) };
            s.TempSourceId ??= f.IsGpu ? _main.GpuTempId : _main.CpuTempId;
            f.Load(s);
        }
        _main.OnSettingsEdited();
        return $"{string.Join(", ", fans.Select(f => f.Name))} → {mode}" + (mode == FanModes.Fixed ? $" {fans[0].FixedPercent:0}%" : "");
    }

    private string SetFanCurve(JsonElement a)
    {
        var fans = ResolveFans(L(a, "fan_ids"));
        if (!a.TryGetProperty("points", out var pe) || pe.ValueKind != JsonValueKind.Array) throw new ArgumentException("points is required.");
        var pts = pe.EnumerateArray().Select(x => new CurvePoint(N(x, "t") ?? throw new ArgumentException("each point needs t"),
                                                                 N(x, "p") ?? throw new ArgumentException("each point needs p"))).ToList();
        if (pts.Count is < 2 or > 8) throw new ArgumentException("Use 2–8 points.");
        var source = ResolveTemp(S(a, "temp_source"));
        foreach (var f in fans)
        {
            var s = f.Settings.Clone();
            s.Mode = FanModes.Curve;
            var curve = pts.Select(p => new CurvePoint(p.T, f.Kind == ChannelKind.Pump ? Math.Max(40, p.P) : p.P));
            s.Points = Curve.Normalize(curve);
            s.TempSourceId = source?.Id ?? s.TempSourceId ?? (f.IsGpu ? _main.GpuTempId : _main.CpuTempId);
            if (N(a, "hysteresis") is { } h) s.Hysteresis = Math.Clamp(h, 0, 10);
            if (N(a, "ramp_up") is { } u) s.RampUp = Math.Clamp(u, 1, 100);
            if (N(a, "ramp_down") is { } d) s.RampDown = Math.Clamp(d, 1, 100);
            f.Load(s);
        }
        _main.OnSettingsEdited();
        var sensor = _main.Temps.FirstOrDefault(t => t.Id == fans[0].Settings.TempSourceId)?.Name ?? "?";
        return $"Curve set on {string.Join(", ", fans.Select(f => f.Name))} (source: {sensor}).";
    }

    private string SavePreset(JsonElement a)
    {
        var name = S(a, "name");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name is required.");
        var p = _main.SaveCurrentAsPreset(name, S(a, "description"));
        return $"Saved preset '{p.Name}' with {p.Channels.Count} fans; it is now active.";
    }

    private string RenameFan(JsonElement a)
    {
        var fan = ResolveFans(L(a, "fan_id") ?? L(a, "fan_ids"), controllableOnly: false).First();
        fan.Name = S(a, "name") ?? "";
        return $"Renamed to {fan.Name}.";
    }

    private static List<double> Percents(JsonElement a) =>
        a.TryGetProperty("fan_percents", out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetDouble()).ToList()
            : throw new ArgumentException("fan_percents is required.");

    private List<string>? LabFanIds(JsonElement a) => L(a, "fan_ids") is { } ids ? ResolveFans(ids).Select(f => f.Id).ToList() : null;

    private string RunThermal(JsonElement a)
    {
        var steps = Percents(a);
        var secs = (int)Math.Round(N(a, "seconds_per_step") ?? 90);
        var load = S(a, "load") ?? "both";
        _main.Labs.StartThermal(steps, secs, load, LabFanIds(a), byAssistant: true);
        _main.Navigate("labs");
        var minutes = Math.Ceiling(steps.Distinct().Count() * Math.Clamp(secs, 20, 900) / 60.0);
        return $"Thermal Lab started ({steps.Count} steps, ~{minutes:0} min, load {load}). You'll receive an automatic message when it finishes; end your turn now and tell the user what is happening.";
    }

    private string RunNoise(JsonElement a)
    {
        var steps = Percents(a);
        var perFan = B(a, "per_fan") ?? false;
        _main.Labs.StartNoise(steps, perFan, LabFanIds(a), byAssistant: true);
        _main.Navigate("labs");
        return "Noise Lab started. A sheet asks the user to rate each step (they can also tell you and you call rate_noise). You'll receive an automatic message when it finishes; end your turn now.";
    }

    private string LabStatus() => new JsonObject
    {
        ["state"] = _main.Labs.State,
        ["status"] = _main.Labs.Status,
        ["progress_pct"] = Math.Round(_main.Labs.Progress),
        ["waiting_for_rating"] = _main.Labs.PendingRatingSheet?.Detail,
    }.ToJsonString();

    private string StopLab()
    {
        if (!_main.Labs.Busy && !_main.Stress.CpuRunning && !_main.Stress.GpuRunning) return "Nothing is running.";
        _main.Labs.Runner.Cancel(); // also unblocks a noise step waiting for a rating, without recording one
        _main.Stress.StopAll();
        return "Stopping; normal fan control resumes within a second.";
    }

    private string SetLighting(JsonElement a)
    {
        _main.Lighting.Apply(S(a, "backend"), S(a, "effect"), S(a, "color"), S(a, "color2"), N(a, "speed"), N(a, "brightness"));
        var r = _main.Config.Rgb;
        return $"Lighting: {r.Effect} {r.Color} at {r.Brightness:0}% ({_main.Lighting.Status}).";
    }

    private string LightingLayout()
    {
        var l = _main.Lighting;
        var r = _main.Config.Rgb;
        static JsonObject Cal(ColorCalibration c) => new()
        {
            ["red"] = Math.Round(c.Red * 100, 1), ["green"] = Math.Round(c.Green * 100, 1), ["blue"] = Math.Round(c.Blue * 100, 1), ["gamma"] = c.Gamma,
        };
        var zones = new JsonArray();
        foreach (var z in l.Zones)
        {
            zones.Add(new JsonObject
            {
                ["key"] = z.Key, ["name"] = z.Name, ["device"] = z.Info.Device, ["led_count"] = z.Info.Count,
                ["leds_per_fan"] = z.LedsPerFan,
                ["colors"] = new JsonArray(z.Leds.Select(c => (JsonNode)c!).ToArray()),
                ["calibration"] = r.Calibration.TryGetValue(z.Key, out var own) ? Cal(own) : "uses '*'",
            });
        }
        return new JsonObject
        {
            ["status"] = l.Status, ["effect"] = r.Effect, ["brightness"] = r.Brightness,
            ["test_color"] = l.TestColor,
            ["calibration_all"] = Cal(l.CalibrationFor("*")),
            ["zones"] = zones,
        }.ToJsonString();
    }

    private string SetLedColors(JsonElement a)
    {
        var zone = _main.Lighting.FindZone(S(a, "zone") ?? throw new ArgumentException("zone is required."));
        if (N(a, "leds_per_fan") is { } per) zone.LedsPerFan = (int)Math.Round(per);
        var colors = zone.Leds.ToList();
        if (S(a, "fill") is { } fill) colors = Enumerable.Repeat(Snowfall.Rgb.Rgb.Parse(fill).Hex, colors.Count).ToList();
        var given = L(a, "colors") ?? new List<string>();
        int start = Math.Max(0, (int)Math.Round(N(a, "start") ?? 0));
        bool repeat = B(a, "repeat") ?? false;
        if (given.Count > 0)
        {
            int end = repeat ? colors.Count : Math.Min(colors.Count, start + given.Count);
            for (int i = start; i < end; i++) colors[i] = Snowfall.Rgb.Rgb.Parse(given[(i - start) % given.Count]).Hex;
        }
        _main.Lighting.SetLedColors(zone.Key, colors);
        return $"{zone.Name}: {colors.Count} LEDs set" + (zone.LedsPerFan > 0 ? $" ({zone.LedsPerFan} per fan)" : "") + "; effect Per-LED.";
    }

    private string SetCalibration(JsonElement a)
    {
        var l = _main.Lighting;
        var raw = S(a, "zone");
        var key = raw is null or "*" ? "*" : l.FindZone(raw).Key;
        if (B(a, "reset") == true) l.ResetCalibration(key);
        if (N(a, "red") != null || N(a, "green") != null || N(a, "blue") != null || N(a, "gamma") != null)
            l.SetCalibration(key, c =>
            {
                if (N(a, "red") is { } rr) c.Red = rr / 100;
                if (N(a, "green") is { } g) c.Green = g / 100;
                if (N(a, "blue") is { } b) c.Blue = b / 100;
                if (N(a, "gamma") is { } gm) c.Gamma = gm;
            });
        var cal = l.CalibrationFor(key);
        return $"Calibration {(key == "*" ? "all zones" : key)}: R {cal.Red * 100:0.#}% G {cal.Green * 100:0.#}% B {cal.Blue * 100:0.#}% gamma {cal.Gamma:0.##}.";
    }

    private string ShowTestColor(JsonElement a)
    {
        var color = S(a, "color") ?? throw new ArgumentException("color is required.");
        var l = _main.Lighting;
        if (color.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            l.ShowTestColor(null, null);
            return "Test colour off; back to " + _main.Config.Rgb.Effect + ".";
        }
        var raw = S(a, "zone");
        var key = raw is null or "*" ? null : l.FindZone(raw).Key;
        l.ShowTestColor(color, key);
        _main.Navigate("lighting");
        return $"Showing {Snowfall.Rgb.Rgb.Parse(color).Hex} on {key ?? "all zones"} at {_main.Config.Rgb.Brightness:0}% brightness, and as a swatch on the Lighting page.";
    }

    private string Navigate(JsonElement a)
    {
        var page = S(a, "page") ?? "overview";
        if (page == "fan")
        {
            var f = ResolveFans(L(a, "fan_id"), controllableOnly: false).First();
            _main.Navigate("fan:" + f.Id);
            return "Showing " + f.Name;
        }
        _main.Navigate(page);
        return "Showing " + page;
    }

    // ------------------------------------------------------------------ chat presentation

    /// <summary>Human-readable line for a tool call shown in the chat.</summary>
    public static string Describe(string tool, string args) => tool switch
    {
        "get_status" => "Read live fan & sensor status",
        "set_fan_mode" => "Changed fan mode",
        "set_fan_curve" => "Updated fan curve",
        "apply_preset" => "Applied a preset",
        "save_preset" => "Saved a preset",
        "delete_preset" => "Deleted a preset",
        "rename_fan" => "Renamed a fan",
        "run_thermal_lab" => "Started the Thermal Lab",
        "run_noise_lab" => "Started the Noise Lab",
        "rate_noise" => "Recorded a noise rating",
        "get_lab_status" => "Checked lab progress",
        "get_lab_results" => "Read lab results",
        "stop_lab" => "Stopped the lab",
        "set_lighting" => "Changed lighting",
        "get_lighting_layout" => "Read the LED layout",
        "set_led_colors" => "Painted LEDs",
        "set_color_calibration" => "Adjusted colour calibration",
        "show_test_color" => "Showed a test colour",
        "navigate" => "Opened a page",
        _ => tool,
    } + Detail(tool, args);

    private static string Detail(string tool, string args)
    {
        try
        {
            using var d = JsonDocument.Parse(args);
            var a = d.RootElement;
            return tool switch
            {
                "apply_preset" or "save_preset" or "delete_preset" when S(a, "name") is { } n => $" · {n}",
                "set_fan_mode" when S(a, "mode") is { } m => $" · {m}" + (N(a, "fixed_percent") is { } p ? $" {p:0}%" : ""),
                "set_lighting" when S(a, "effect") is { } e => $" · {e}",
                "set_led_colors" when S(a, "zone") is { } z => $" · {z}",
                "show_test_color" when S(a, "color") is { } c => $" · {c}",
                "navigate" when S(a, "page") is { } pg => $" · {pg}",
                "rate_noise" when N(a, "rating") is { } r => $" · {r:0}/10",
                _ => "",
            };
        }
        catch { return ""; }
    }

    // ------------------------------------------------------------------ system prompt

    public static string SystemPrompt(MainViewModel main)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            You are the assistant built into Snowfall, a fan-control and RGB app for the user's Windows PC (a replacement for MSI Center).
            You control the app through the `snowfall` MCP tools. You have no shell or file access, and you don't need any.

            The PC: MSI X870E GAMING PLUS WIFI (MS-7E70) board with a Nuvoton NCT6687D fan controller, AMD Ryzen 7 7800X3D,
            NVIDIA RTX 5070 Ti. The 7800X3D's limit is 89 °C (it clock-throttles there by design; sustained 80–85 °C under an
            all-core stress test is normal for it, gaming usually runs 60–75 °C). The RTX 5070 Ti manages itself well in Auto
            (zero-RPM fan stop at idle); only take GPU fans off Auto when the user asks or for a Max-Cooling profile.

            Safety rules (the app also enforces an emergency 100% override at the configured emergency temperature):
            - Never leave a pump below 40%; prefer 60%+ for AIO pumps under load. Pumps should not follow aggressive noise-saving curves.
            - Every CPU-fan/case-fan curve must reach 100% at or below 90 °C.
            - Ask before starting the Thermal Lab (hot, loud, several minutes) or the Noise Lab (needs the user to listen and rate).
            - After starting a lab, end your turn: you'll get an automatic message when it is done. Don't poll in a loop.

            How to optimize:
            - Call get_status first to learn fan ids, names and the current setup.
            - Thermal Lab = sustained temperature at each fixed fan duty under full load. Noise Lab = the user's loudness rating (0–10)
              at each duty/RPM. Combine them: the lowest duty that keeps temps acceptable for a use case, while staying under the
              loudness the user accepts for that use case (browsing: ≤2 "whisper"; gaming: ≤5; rendering/benchmarks: anything).
            - Typical use-case presets: "Desk Silent" (idle/browsing), "Gaming", "Max Cooling". Build each with set_fan_curve on the
              right fans, then save_preset. Use hysteresis 2–4 °C and gentle ramp-down to avoid audible fan hunting.
            - If lab data is missing, offer to run the lab(s) and suggest sensible steps: Thermal [100, 80, 60, 45, 30] × 90 s;
              Noise [20, 30, 40, 50, 60, 70, 85, 100].

            Lighting: get_lighting_layout lists the ARGB zones. set_led_colors paints individual LEDs (Per-LED effect). The case fans are Corsair RS120 ARGB (8 LEDs each, daisy-chained).
            Colour calibration from a photo: show_test_color #FFFFFF, ask the user to photograph the fans next to the swatch on
            screen; where the LEDs look tinted, lower that channel's gain with set_color_calibration (e.g. bluish white → lower
            blue to ~70–80 %, greenish → lower green). Then check mixed colours (#FF9500 orange, #FF2D55 pink, #5AC8FA teal);
            if they look washed out or too white, raise gamma toward 1.8–2.4. Change in small steps and re-check.

            Style: concise and friendly, plain sentences, short lists when helpful. Mention actual numbers (°C, RPM, %).
            The user may be talking through Windows voice typing, so be tolerant of transcription mistakes.
            """);
        sb.AppendLine();
        sb.AppendLine($"Current mode: {(main.IsDemo ? "DEMO (simulated hardware — say so if the user seems to expect real readings)" : "real hardware")}.");
        sb.AppendLine($"Hardware backend: {main.HardwareDescription}.");
        sb.AppendLine($"Fans: {string.Join("; ", main.Fans.Select(f => $"{f.Name} [{f.Kind}{(f.CanControl ? "" : ", monitor only")}]"))}.");
        return sb.ToString();
    }
}
