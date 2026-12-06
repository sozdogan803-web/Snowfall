# Snowfall

**Fan control and RGB for MSI motherboards, without MSI Center.**

Snowfall replaces MSI Center's fan and lighting features with one small Windows app that starts instantly, stays
out of your way, and doesn't install half a dozen background services to change a fan curve. It also ships an
open, documented driver for the Mystic Light controller on MSI's 800-series boards, including the smooth built-in
effects MSI keeps to itself
([protocol write-up](docs/msi-mystic-light-0076.md)).

![Overview](screenshots/overview.png)

## Why this exists

Because MSI Center is a mess, and the mess looks deliberate.

Here's what it took to get a fan to glow a colour on an MSI X870E board:

- **The RGB controller has no public documentation.** No spec, no SDK, nothing. The only supported way to talk to
  it is MSI's own app. To use the hardware you paid for with anything else, you have to reverse-engineer it. So we did.
- **MSI's software won't stay closed.** Stop the Mystic Light service and set MSI's services to manual, and a
  hidden logon scheduled task still relaunches `LEDKeeper2` on the next reboot. It grabs the RGB controller, and
  every other tool's lighting goes dark. You don't find out why until you go digging through Task Scheduler.
- **It fights anything else that touches your fans or lights.** MSI Center and its services keep overriding fan
  speeds and RGB. The official answer is to use only MSI Center.
- **The good stuff is locked behind their app.** The controller can run smooth breathing, rainbow, meteor and
  lightning effects all by itself. Third-party tools couldn't use them, because the format was secret, so they had
  to stream frames to a chip that takes **93 ms per header per frame**. That's 2.7 fps for four headers. Your
  "RGB" stutters, and it isn't the open-source tool's fault.
- **To change a fan curve you get** a suite of always-running services, an updater, an "ecosystem" and a dashboard.

Is it on purpose? We can't read MSI's minds. But when the open alternative has to reverse-engineer your lighting
chip just to make a fan breathe smoothly, and your own software sneaks itself back in after the user turned it off,
"on purpose" stops sounding like a conspiracy theory. Hardware you own should be controllable by software you choose.

So: the protocol is now [documented](docs/msi-mystic-light-0076.md), the driver is
[about 120 lines](Snowfall/Rgb/MsiGen1.cs), and the licence is GPL-3.0. MSI, feel free to publish the spec
yourselves next time.

## What it does

**Fans**
- Per-header fan curves with a drag-and-drop editor, hysteresis and separate spin-up and spin-down rates
- Presets: Silent, Balanced, Performance and Full Speed, plus your own, switchable from the toolbar or tray
- Emergency override: CPU, pump and case fans go to 100% if the CPU hits a temperature you choose
- Every fan goes back to BIOS control when Snowfall exits

**Thermal & Noise Labs**
- Thermal Lab puts the CPU and/or GPU under full load at each fan speed and records the temperatures
- Noise Lab steps the fans up while you rate how loud each step is
- One click turns the results into tuned presets

**Lighting**
- MSI 800-series boards driven directly (no MSI software, no OpenRGB needed for the board)
- Effects the chip runs itself, perfectly smooth: Breathing, Wave, Colour ring, Flame, Meteor, Lightning, and
  Rainbow versions
- Streamed effects: Spectrum, Gradient, Aurora, Candle, Twinkle, Police, CPU temperature, per-LED painting
- Per-LED editor laid out as fan rings, plus per-zone colour calibration so cheap LEDs match the screen
- Every other RGB device via [OpenRGB](https://openrgb.org)'s SDK server

**Assistant**
- A Claude assistant (through [Claude Code](https://claude.com/claude-code), using your Claude login, no API key)
  that can read sensors, edit curves, run the labs and build presets. Snowfall gives it a local MCP server.
- Optional: [`extras/claude-signal.ps1`](extras/claude-signal.ps1) makes your fans breathe orange when Claude Code
  finishes a task and red when it needs an answer (see below)

| | |
|---|---|
| ![Fan curve](screenshots/fan.png) | ![Labs](screenshots/labs.png) |
| ![Lighting](screenshots/lighting.png) | ![Assistant](screenshots/assistant.png) |

## Install

Download **Snowfall-Setup** from [Releases](https://github.com/sozdogan803-web/Snowfall/releases/latest) and run
it. It includes everything Snowfall needs except the PawnIO driver; if that's missing, the last page offers to open
pawnio.eu for you.

The installer isn't code-signed, so Windows SmartScreen may say "Windows protected your PC". Click
**More info → Run anyway**.

Uninstall from Settings → Apps. That hands the fans back to the BIOS and removes the sign-in task. Your settings in
`%APPDATA%\Snowfall` are kept.

## Requirements

- Windows 10 or 11, x64
- [PawnIO](https://pawnio.eu/), the signed driver LibreHardwareMonitor uses to reach the fan controller
- Administrator rights (fan control needs them; Snowfall can start elevated at sign-in without a UAC prompt)
- Optional: OpenRGB with its SDK server enabled, for RGB devices other than an MSI 800-series board
- Optional: Claude Code, for the assistant

Tested on an MSI X870E GAMING PLUS WIFI (Nuvoton NCT6687D-R fan controller). Other boards that
LibreHardwareMonitor supports should work for fans; the direct RGB driver is for USB `0DB0:0076` only.

**Quit MSI Center first.** If it's running it will fight Snowfall for the fans and lights. To stop it for good,
set its services to manual *and* disable the scheduled task that relaunches `LEDKeeper2`.

## Build and run

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet build Snowfall/Snowfall.csproj -c Release
Snowfall/bin/Release/net8.0-windows/Snowfall.exe
```

`--demo` runs against simulated hardware (no admin, nothing real is touched). `--tray` starts hidden in the
notification area.

To build the installer, install [Inno Setup](https://jrsoftware.org/isinfo.php) 6.7 or later and run
`installer/build.ps1`. It publishes a self-contained build, draws the installer art from `screenshots/` and writes
`installer/Output/Snowfall-Setup-<version>.exe`.

## Claude Code status lights

Add hooks to `~/.claude/settings.json` that call the script, replacing the path:

```json
"hooks": {
  "Stop": [{ "hooks": [{ "type": "command", "async": true,
    "command": "powershell -NoProfile -ExecutionPolicy Bypass -File C:/path/to/claude-signal.ps1 done" }] }],
  "PermissionRequest": [{ "matcher": "*", "hooks": [{ "type": "command", "async": true,
    "command": "powershell -NoProfile -ExecutionPolicy Bypass -File C:/path/to/claude-signal.ps1 ask" }] }],
  "UserPromptSubmit": [{ "hooks": [{ "type": "command", "async": true,
    "command": "powershell -NoProfile -ExecutionPolicy Bypass -File C:/path/to/claude-signal.ps1 clear" }] }]
}
```

The colour keeps breathing until you answer, or until you click or type in the Claude or Snowfall window.

## Known limits

- On MSI boards, streamed effects update about 10 times a second per header (a hardware limit, see the
  [write-up](docs/msi-mystic-light-0076.md)). Untick "Lights connected" on empty headers so they aren't streamed.
- The direct driver assumes 40 LEDs per header.
- On the tested board the case-fan headers follow speed changes at only ~2% per second, while the CPU fan follows
  immediately. The cause is the board's fan controller; Snowfall can't change it.

## Safety

Fan control software can cook hardware if it's misconfigured. Snowfall hands every fan back to the BIOS when it
exits, runs fans flat out if it loses a temperature sensor, and has an emergency override. Still: watch your temps
after changing curves. No warranty (see the licence).

## Credits

- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0): sensors and fan control
- [PawnIO](https://pawnio.eu/): the driver underneath it
- [OpenRGB](https://openrgb.org) and [OpenRGB.NET](https://github.com/diogotr7/OpenRGB.NET): every other RGB
  device. OpenRGB's work on this controller was the starting point for the direct driver.
- [SignalRGB](https://signalrgb.com): its per-LED setup for this controller matches the one used here
- [ILGPU](https://ilgpu.net): GPU load for the Thermal Lab

## Licence

[GPL-3.0](LICENSE). Not affiliated with or endorsed by MSI. MSI and Mystic Light are trademarks of Micro-Star
International Co., Ltd.
