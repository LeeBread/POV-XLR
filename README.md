# POV-XLR

> Formerly "GoXLR Control". Settings, logs and backups still live in `%LOCALAPPDATA%\GoXLRControl` (the data folder keeps its old name).

A replacement for the TC-Helicon GoXLR App (full-size GoXLR), built from a reverse-engineering
study of GoXLR App 1.6.4. It uses TC-Helicon's own USB driver, reads your existing profiles,
mic profiles and effect presets, and keeps working when its window is closed.

## How it is put together

```
POV-XLR.exe  (tray service, always running)
  ├─ owns the mixer through goxlr_audioapi_x64.dll (the installed TC-Helicon driver)
  ├─ runs the button logic (tap/hold mutes, cough, effects, preset banks, sampler)
  ├─ sampler engine (plays/records on the GoXLR "Sample" device)
  ├─ global hotkeys, Stream Deck plugin compatibility
  └─ local web server on http://127.0.0.1:14564 (this machine only)
        └─ control panel window (Edge app window) – close it any time
```

Closing the control panel does nothing to the mixer. Only **Exit** in the tray menu stops the service.

## Running it

1. Fully close the official GoXLR App, including its tray icon. The two apps use the same
   exclusive device lock, so POV-XLR waits (and says so) while the official app is open.
2. Run `dist\POV-XLR.exe`. The control panel opens; the tray icon stays.
3. Optional: Settings → *Start POV-XLR with Windows* (per-user, no admin).

`POV-XLR.exe --mock` runs without hardware against a scratch copy of your GoXLR folder
(your real profiles are never touched in mock mode). `--mock-mini` does the same but behaves like a
GoXLR Mini. `--background` starts without opening the panel.

## GoXLR Mini

The Mini (USB id 0x8FE4) is detected automatically. The official app sends it the same commands as
the full-size unit and the firmware ignores what it lacks, so POV-XLR does the same with three
differences taken from the official app and the hardware:

- Fader screen images and encoder rings are not sent (the Mini has neither).
- Lighting animation mode 4 (Ripple) is sent as off, as the official app does for the Mini.
- Encoder bytes in the Mini's input report are ignored.

The panel hides the Effects and Sampler tabs, the screen editor and the knob/pad view, and the Mic
tab shows the Mini's 6-band EQ. The Sampler channel still appears in Routing, because the Mini
creates that audio device too. Mini support is built from the official app's code; it has not been
tried on a real Mini yet.

Build: `dotnet build GoXLRControl.slnx`, tests: `dotnet run --project tests/GoXLR.SelfTest`.

## Files

| What | Where |
|---|---|
| Profiles, mic profiles, presets, samples | `Documents\GoXLR\...` (same as the official app) |
| Settings, log | `%LOCALAPPDATA%\GoXLRControl\settings.json`, `service.log` |

## Differences from the official app (bugs not carried over)

- **No crash on start with unusual monitor layouts.** The official app crashes in its monitor-layout
  code when Windows reports no display at (0,0) (`FUN_008c0e40` runs off the end of the list).
  This app has no such code: the panel is a normal browser window.
- **Runs in the background**; the window is optional.
- **Hotkeys work globally**, not only while the window has focus.
- **Reverb tail level is sent.** The official parameter table misspells `REVERB_TAILLEVEL` as
  `REVERB_TAILEVEL`, so that preset value never reaches the mixer there.
- **Recording file names use a 24-hour clock** (the official `%I` format collides AM/PM).
- **Pressing two hardware buttons together works.** The official press handler only acts on the
  first matching button in a fixed order.
- No analytics, no update pings.

## Not included

- **Firmware updates.** Use the official app for those; a bad write can brick the mixer.

See `docs/TESTING.md` before first use and `docs/PROTOCOL.md` for how the protocol was recovered.
