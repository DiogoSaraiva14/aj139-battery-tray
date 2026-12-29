<div align="center">

# AJ139 Battery Tray

**Battery level and DPI stage of the AJAZZ AJ139 V2 MC wireless mouse, in your Windows tray.**

[![CI](https://github.com/DiogoSaraiva14/aj139-battery-tray/actions/workflows/ci.yml/badge.svg)](https://github.com/DiogoSaraiva14/aj139-battery-tray/actions/workflows/ci.yml)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4)
![.NET Framework](https://img.shields.io/badge/.NET%20Framework-4.x-512BD4)
![Size](https://img.shields.io/badge/exe-~39%20KB-brightgreen)
![Read-only](https://img.shields.io/badge/mouse-read--only-informational)
![License](https://img.shields.io/badge/license-MIT-blue)

<img src="docs/panel.png" alt="Details panel" width="320">

</div>

The vendor software has no tray mode and no battery percentage, and the USB protocol is undocumented. This app listens to the 2.4G receiver, decodes the mouse's status messages, and shows what it finds.

## Features

- **Tray icon with the battery %.** The colour runs from green to yellow to red as the battery drains, with separate shades for light and dark taskbars.
- **Details panel.** Click the icon for a Windows 11-style panel with the battery, last update, an estimate of time left, and the DPI stages with the active one highlighted.
- **Live DPI.** The active stage updates when you press the DPI button on the mouse.
- **Charging indicator.** A lightning bolt replaces the number while the cable is connected, and the panel says "Charging". A sound and a Windows notification ("Fully charged") fire once, after 3 charging reports in a row at 100 (on the cable the reading reaches 100 a few minutes before it settles). The notification stays in the notification centre until you clear it. To receive it the app creates a Start Menu shortcut named "AJ139 Battery Tray", which Windows requires before it accepts toasts from a desktop exe; the app recreates the shortcut at each start, so delete it only after you stop using the app. The alert needs the receiver plugged in and the PC awake while the charge finishes. After unplugging, the level starts fresh from the next reading.
- **Stable readings.** The mouse reports battery in coarse steps with load dips; the app filters these so the number doesn't jump around (see [Battery display](#battery-display)).
- **Read-only.** It only listens to the receiver and never writes to the mouse.
- **Lightweight.** One ~39 KB exe, ~0% CPU and ~40 MB RAM when idle. The icon appears only while the receiver is plugged in.

<p align="center">
  <img src="docs/icons.png" alt="Tray icons at each battery level, an unknown state and the charging bolt" width="560">
</p>

<p align="center">
  <img src="docs/charging.png" alt="Details panel while charging" width="320">
</p>

## Quick start

Nothing to install. Windows ships the C# compiler (.NET Framework 4.x) that builds it:

```
build.cmd
AJ139Tray.exe
```

To start it with Windows, put a shortcut to `AJ139Tray.exe` in `shell:startup`, or create a Task Scheduler task with an "At log on" trigger (in the task, turn off "Stop the task if it runs longer than 3 days" and the two battery-power conditions, which are on by default). Keep the exe in a folder you can write to: it stores `log.txt` and `dpi.txt` next to itself.

| Option | What it does |
|---|---|
| `--selftest` | Runs the protocol parser against real captured packets (exit code 0 = OK) |
| `--watch [sec]` | Prints live readings to the console |
| `--preview <dir>` | Renders the icon and panel to PNG files |
| `--toast` | Sends a test notification (and creates the Start Menu shortcut) |

## How it works

The receiver (USB `VID 0xA8A5`, `PID 0x2255`) exposes a vendor-defined HID collection on interface `MI_02` (usage page `0xFF01`, 65-byte reports). The mouse sends status messages on it by itself, roughly once a minute and whenever something changes.

| Message | Meaning |
|---|---|
| `AA FA tt xx 38 … D0 pp cc` | Battery report, sent periodically (`tt` = `00`) and on events (`tt` = `AE`). Byte 10 (`pp`) = battery %, byte 11 (`cc`) = `01` while the charging cable is connected |
| `AA FA AE xx 0A … ss` | DPI frame: sent when the DPI button is pressed, and also when the mouse wakes from idle. Byte 10 = current stage (1-based) |
| `AA 0E A5 xx … n a [s1 s2 …]` | DPI settings, sent when the vendor app asks: byte 12 = stage count, byte 13 = active stage, then uint16 LE values |
| `AA 03 …` | Firmware strings (`YJX.co.mouse…`, build dates) |

<sub>Byte offsets include the leading report-ID byte.</sub>

The byte meanings come from watching how values change:

- **Battery:** byte 10 drops slowly with use, reads the same in both message types, and is exactly 100 after a full charge. Byte 4 looked like a percentage at first, but it always equals byte 10 + 11 and reached 111, so it is not a separate reading.
- **DPI button:** the stage number cycles 5 → 6 → 1 → 2 as you press it.
- **DPI settings:** the uint16 values read as 400 / 900 / 1200 / 1600 / 2400 / 3200, which match the vendor app.
- **Charging:** byte 11 went from `00` to `01` the moment the dead mouse was plugged in, and the reports kept coming over the dongle. While it is `01` the % is not a state of charge: it jumped from 0 to 84 in 26 s and then sat at 88–90 for over 30 minutes.
- **Wake-up placeholder:** after the mouse has been idle, it sends the DPI frame without any button press, followed by a battery frame whose byte 10 is always `0x50` (80), whatever the real level (120 of 120 in the logs, true level 100% down to 34%). The app drops an 80 that arrives within 2 s of a DPI frame. The DPI frame is sometimes missed, so the app also holds back an 80 that is the very first reading, and needs two reports to accept a jump below 100.

## Battery display

A full day of raw logs (290 reports, 100% → 90% over about 5 hours) showed:

- **Coarse steps.** The mouse sat at 100%, slid to 90%, then stayed at 90% for almost 4 hours.
- **Short load dips** of 3–20 points that recover on the next report. The value went *up* 57 times during a discharge.
- **Plateaus** make any rate meaningless over less than a couple of hours. (An earlier estimate of ~1.9% per hour came from a single day of wall-clock time; see the full discharge below.)
- **Pauses** of up to ~16 minutes between reports.

So the app:

- shows the **highest of the last 12 reports** (by count, so pauses don't matter), which removes the load dips;
- **only lets the value go down** between charges. It goes up after two reports in a row 10 or more above it (a single 100 is enough), or when all 12 recent reports are above it (a top-up);
- estimates time left from a **straight-line fit over time of use** since the last charge, shown only after 2 hours of use, rounded to hours and worded "up to": the drop gets faster below about 45%, so the line is optimistic. The history is rebuilt from the log after a restart. Gaps over 30 minutes count as no time, because the mouse only reports while awake;
- below **20%** switches to the **median of the last 5 reports** instead of the maximum. Near empty the dips are real voltage sag: in a full discharge the raw value sat at 2–8 for about 15 hours while the max-of-12 rule kept showing 7%;
- ignores readings while the **charging cable** is connected, and starts fresh from the first reading after a real charge;
- shows the percentage as **approximate** (`~90%`).

### A full discharge (28 Nov to 7 Dec)

100% to a dead mouse took about 1,290 reports, roughly **27 hours of use** (gaps up to 30 minutes counted), spread over 7 usage days (9 days on the clock). Gaps of 13–47 hours with the PC off or asleep left the level flat, so idle drain is negligible. That is about **3.7% per hour of use**; two other full discharges, with the mouse left idle more, ran at about 2%. Fitting over wall-clock time instead would have said about 0.35% per hour (~285 hours left), which is why the estimate now counts only time of use. At the very end the shown level read 2% when the raw value reached 0, against 7% before the low-battery rule.

Replaying the first logged day through the filter gives 100 → 97 → 93 → 90 (3 changes). The previous median-of-5 changed 37 times, 18 of them upward.

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| No tray icon | The receiver isn't plugged in, or isn't the 2.4G receiver (`VID A8A5`, `PID 2255`). Bluetooth isn't supported |
| Icon shows `--` | The receiver is present but no report has arrived yet; the mouse sends one about once a minute |
| Percentage looks stuck | Normal: the mouse reports in coarse steps and the app only moves down between charges |
| Something looks wrong | Check `log.txt` next to the exe: it holds every raw status message, DPI change, read error, crash and power event. At 200 KB it rolls into a dated `log-<date>.txt`; the newest 5 are kept. It shows when your PC was in use, so read an excerpt before posting it |
| No "Fully charged" banner | Windows decides whether a new app shows banners. The notification still lands in the notification centre and a sound plays |

## Repository layout

| Path | Purpose |
|---|---|
| `aj139-tray.cs` | The whole app: receiver reader and battery filter, tray icon, details panel |
| `build.cmd` | Builds `AJ139Tray.exe` with the compiler that ships with Windows |
| `tools/hidprobe.ps1` | Read-only probe used to find the protocol |
| `docs/` | Screenshots (regenerate with `AJ139Tray.exe --preview <dir>`) |
| `.github/workflows/ci.yml` | Builds and runs `--selftest` on every push and pull request |
| `LICENSE` | MIT |

`hidprobe.ps1` lists a device's vendor HID channels and logs everything they send:

```
powershell -ExecutionPolicy Bypass -File tools\hidprobe.ps1 -VendorId A8A5 -ProductId 2255 -ListenSec 60
```

## Bluetooth

A read-only probe of the mouse paired over Bluetooth Low Energy (no writes to the command channel):

| Item | Finding |
|---|---|
| Chip | Freqchip, model `Fr-BLE-1.0`, firmware 6.1.2, software 2.2.0 |
| Standard services | Generic Access, Generic Attribute, Device Information, HID over GATT. **No Battery service**, and Windows shows no battery percentage for the device |
| Vendor service | `02F00000-0000-0000-0000-00000000FE00` with four characteristics: `FF00` (read, empty), `FF03` (read, empty), `FF02` (read + notify, reads `ntf_enable`), `FF01` (write, the command channel) |
| Notifications | Enabling them on `FF02` worked, but nothing arrived in 150 s. Over the 2.4G receiver the mouse sends a status report about once a minute by itself; over Bluetooth it seems to answer only after a command on `FF01`. The probe's listener may also have missed events |

So the tray cannot show the battery over Bluetooth, and the app only appears while the 2.4G receiver is plugged in. Getting the battery over Bluetooth would need the command protocol, which is not published and was not guessed at. The AJAZZ vendor app only works over the dongle or the cable, so there is nothing to capture for Bluetooth, and it is not planned.

## Roadmap

- [x] Full discharge test (100% to dead mouse) and the filter fixes it led to.
- [x] Charging detection (byte 11) and low-battery filter.
- [x] **Full-charge signal:** confirmed on 28 Nov: on the cable the reading sat at 88–90 for over an hour, climbed to 100 and then stayed there; the charging flag stays on until unplugging. The alert is a toast plus a sound.
- [x] **Second full discharge** (28 Nov to 7 Dec): low-battery rule confirmed (shown 2% at raw 0), time-left estimate fixed to count time of use, rolled logs kept.
- [x] **Bluetooth probe (28 Nov):** read-only look at the mouse over Bluetooth Low Energy, see [Bluetooth](#bluetooth). No battery is readable without the vendor command protocol.
- [x] **Bluetooth battery / DPI switching:** decided against. The vendor app only works over the dongle or the cable, so there is no protocol to learn, and the tray stays read-only.

## Contributing

Issues and pull requests are welcome. Before sending a change, run `build.cmd` and `AJ139Tray.exe --selftest`; CI does the same. Log excerpts from `log.txt` are the most useful thing to attach to a battery bug.

## Notes

- The protocol was inferred from observation, so the byte meanings are a best reading, not official.
- Only the 2.4G receiver is supported. Over Bluetooth this mouse has no standard battery service (checked on 28 Nov), so the tray can't read it there.
- Not affiliated with AJAZZ.

## License

[MIT](LICENSE).

