# MSI Mystic Light, 800-series boards (USB `0DB0:0076`)

The RGB controller on MSI's 800-series motherboards (X870E, X870, B850 and friends) is undocumented. MSI ships no
SDK, no spec, and no way to drive it except through MSI Center. This is what it actually speaks, worked out for
interoperability by studying MSI's own software and probing the controller directly on an
**MSI X870E GAMING PLUS WIFI (MS-7E70)**. No MSI code is included here or anywhere in this repository.

The working driver is [`Snowfall/Rgb/MsiGen1.cs`](../Snowfall/Rgb/MsiGen1.cs) (about 120 lines, no dependencies
beyond Windows' own `hid.dll` and `cfgmgr32.dll`).

## The device

| | |
|---|---|
| USB ID | VID `0x0DB0`, PID `0x0076` (OpenRGB calls this the "761" controller) |
| HID usage page | `0xFF00` (vendor-defined) |
| Feature report length | 761 bytes |
| Input / output report length | 64 bytes |
| Admin rights needed? | **No.** Any user can open it. |

Finding it: list the device interfaces for the HID class GUID `4D1E55B2-F16F-11CF-88CB-001111000030`
(`CM_Get_Device_Interface_List`), take the path containing `vid_0db0&pid_0076`, open it with `CreateFile`
(read/write, share read/write), then talk to it with `HidD_GetFeature` / `HidD_SetFeature`.

## Area settings: feature report `0x50`, 290 bytes

Reading report `0x50` returns the current settings, so read-modify-write is safe.

| Byte | Meaning |
|---|---|
| 0 | Report ID `0x50` |
| 1 + 16·i | Row *i* (16 bytes each, see below) |
| 289 | **Save to the controller's flash.** Leave it `0` unless you really mean it: setting it on every update wears the flash for nothing. |

Rows:

| Row | Header |
|---|---|
| 0 | JARGB 1 |
| 1 | JARGB 2 |
| 2 | JARGB 3 |
| 3 | JAF (the ARGB header meant for MSI's own fans) |
| 4–16 | JPIPE / JRGB / onboard zones (not explored) |
| 17 | "Select all" row |

Each 16-byte row:

| Offset | Meaning |
|---|---|
| 0 | Mode (table below) |
| 1–3 | Colour 1, R G B |
| 4–6 | Colour 2 |
| 7–9 | Colour 3 |
| 10–12 | Colour 4 |
| 13 | Colour count − 1 (0–3) |
| 14 | Flags: `selectAll << 7 \| direction << 6 \| userColour << 5 \| brightness(0–5) << 2 \| speed(0–2)` |
| 15 | Cycle (OpenRGB writes `0x78`) |

`userColour` = 0 makes the controller cycle its own rainbow instead of colour 1. That's how Snowfall gets its
"Rainbow breathing / meteor / lightning" effects.

Modes:

| Value | Mode | Notes |
|---|---|---|
| 0 | Off | |
| 1 | Wave | rainbow wave |
| 2 | Steady | static colour |
| 3 | Flame | |
| 4 | Breathing | |
| 5 | Colour ring | |
| 6 | Lightning | |
| 7 | Recreation | not yet identified visually |
| 8 | Meteor | |
| 9 | Advanced | per-LED frames (next section) |

Every mode except 9 is rendered by the controller itself and is **perfectly smooth**. That matters, because the
per-LED path is not.

The per-LED setup OpenRGB and SignalRGB use is row bytes `09 FF0000 00FF00 0000FF FFFFFF 03 15 78` on rows 0–3,
and the same with the last two bytes `95 00` on row 17.

## Per-LED frames: feature report `0x51`, 761 bytes

Only honoured for headers whose row is in mode 9. In any other mode the controller silently ignores them.

| Byte | Meaning |
|---|---|
| 0 | `0x51` |
| 1 | `0x09` |
| 2 | Header type: `0x08` JAF, `0x04` JARGB |
| 3 | JARGB number − 1 (0, 1, 2); 0 for JAF |
| 4–5 | 0 |
| 6 | LED count |
| 7… | R G B per LED |

Measured, the part nobody tells you:

- **Every `HidD_SetFeature` of a frame takes 93 ms.** It doesn't matter how many LEDs you send, or what the other
  headers are doing. That's **10.8 frames per second for one header**, and **2.7 fps if you update all four**.
  Fades streamed this way visibly step. Use the controller's own modes for anything that should look smooth.
- Buffers shorter than 727 bytes fail with `ERROR_INVALID_PARAMETER` (87). Send the full 761.
- Reading report `0x51` back gives you the configuration, not the LEDs being shown.

So a sensible driver:

1. Uses the controller's built-in modes whenever an effect matches (breathing, wave, meteor, …).
2. Streams per-LED frames only to the headers that actually have something plugged in.
3. Never sets the flash byte.

OpenRGB's driver for this controller streams all four headers every frame, which is why it caps out near 2.7 fps
on these boards. That's not a dig at OpenRGB: without docs there was no way to know.

## Other report IDs

MSI's software also knows about report IDs `0x01` (general), `0x90` ("Gen2" area settings), `0xB0 + port`
("Gen2" per-LED, addressed by strip) and `0x5A` (acknowledge). Snowfall doesn't use them and they're untested here.

## Still unknown

- What mode 7 ("Recreation") looks like.
- Whether colour count > 0 gives multi-colour variants of breathing, meteor and so on.
- Rows 4–16.
- Strips longer than 40 LEDs per header (Snowfall assumes 40, like OpenRGB).

Found something? PRs welcome.
