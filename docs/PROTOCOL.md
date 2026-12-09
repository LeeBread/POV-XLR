# GoXLR control protocol (as used by GoXLR App 1.6.4)

Recovered with REA + Ghidra 12.1.4 from `GoXLR App.exe` (x86, SHA-256 `0694bd8b…6162`).
Full evidence, with OBSERVED / INFERRED labels and function addresses, is in `docs/research/`:
`commands.md` (every call site), `profile_model.md` (value encodings, ID tables),
`app_behaviour.md` (button logic, sampler, hotkeys, Stream Deck).

## Transport
- Driver: Thesycon TUSBAUDIO, shipped as `goxlr_audioapi_x64.dll` in the driver folder.
- Exclusive access: named mutex `Global\TCAT.Dice.Mutex.<device instance id>` with `\ / &` → `.`.
- Requests: `TUSBAUDIO_ClassVendorRequestOut(h, 1, 0, 2, ifc, 0, buf, len, …)`; replies:
  `…RequestIn(h, 1, 0, 3, ifc, 0, …)`; `ifc` = audio-control interface number from the device
  properties (u32 at byte 784). After sending, the app waits for a device notification, then reads.

## DCP frame (FUN_0061fb60)
```
u32 (cmd & 0xFFF) << 12 | (sub & 0xFFF)
u32 seq << 16 | payloadLength
u32 0            (reply: status, 0 = OK)
u32 0
payload
```
cmd 0 / sub 0 resets the sequence counter.

## Commands
| cmd | sub | payload | meaning |
|---|---|---|---|
| 0x000 | 0 / 1 / 2 | | reset / category probe / system info |
| 0x800 | 0 | reply 12 B: u32 buttons, 4 × knob, 4 × fader | input state |
| 0x801 | 0 | n × {u32 key, i32 value} | effect + mic DSP parameters |
| 0x802 | fader | 1-bit bitmap | scribble strip (format not decoded) |
| 0x803 | 0 | 130 × u32 colour | colour map |
| 0x804 | row | 13 × u16 (0x2000 = unity) | routing row |
| 0x805 | fader | u32 channel | fader assignment |
| 0x806 | mix<<4 \| ch | u8 0..255 | volume (mix 1 = submix) |
| 0x808 | 0 | 24 B | button LED states |
| 0x809 | channel | u8 | channel mute |
| 0x80a | encoder | i8 | knob LED position |
| 0x80b | 0 | n × {u32 key, u32 value} | mic type / gain (16.16 dB) |
| 0x80c | 0 | reply u16 | mic level meter |
| 0x80f | 0 / 1 | reply | firmware versions / serial |
| 0x810 | 0..5 | | firmware update (not used here) |
| 0x811 | encoder | 2 B | knob ring mode |
| 0x814 | fader | 2 B [gradient, meter] | fader light style |
| 0x816 | 0 | 5 B | lighting animation |

Channel IDs: mic 0, line in 1, console 2, system 3, game 4, chat 5, sample 6, music 7,
headphones 8, mic monitor 9, line out 10, bleep 11.

Routing rows (L; R = +1): mic 2, line in 4, console 6, system 8, game 10, chat 12, music 14,
sample 16. Columns (L; R = +1): headphones 0, stream 2, chat 4, sampler 6, line out 8, hard-tune key 12.

Button bits (0x800) = LED byte index (0x808): see `src/GoXLR.Core/Protocol/Ids.cs`.

## Confirmed by traffic capture (2026-12-09)

Captured from GoXLR App 1.6.4 with `tools/dcpcapture` and compared with our output
(`tools/dcpcapture/compare_session.py`). After these fixes the state matches for start-up,
26 recorded hardware actions (effect banks, FX/Megaphone/Robot/HardTune, the four knobs,
cough, bleep, sample banks) and profile switching, except the gaps listed below.

- Transport: `TUSBAUDIO_ClassVendorRequestOut/In` are stdcall with 10 args; the order is
  `..., wIndex, length, buffer, &transferred, timeout` (length before buffer).
- Protocol 2 (global block word 2 = 2): reset is a bare vendor request 1 with no data. The
  device stalls an IN request if the reply is not ready yet; wait for the notification.
- `BLOCK_*` effect keys: 1 = effect on, 0 = off (FX on sends all six at once).
- Mic DSP: the 0x801 block also carries all ten `MIC_EQ_*_BW` = 16, `MIC_GATE_MODE` = 2,
  `MIC_GATE_AMOUNT` = 0, `BLEEP_LEVEL` = -9 and key 0 = 0. EQ frequencies are truncated to an
  integer before `round(24*log2(f/20))` (31.5 Hz -> 15).
- Mic float block (0x80b): packed keys = documented id - 1, IEEE float values: gate
  threshold/attack/release/atten (dB from the atten table), mini EQ F/GAIN/BW (BW default 13),
  comp threshold, ratio (index -> 1.0,1.1,1.2,1.4,1.6,1.8,2,2.5,3.2,4,5.6,8,16,32,64),
  attack, release, makeup, bleep (-9 * 65536 as float).
- Start-up also sends 0x809 for channels 0..10, volumes for main ch 0..10 and submix ch 0..7,
  all 18 routing rows (0/1 are zero), then 0x818 = 00 and 0x817 = 0E 06 02 08 0E 0E 0E 0E
  (first byte 04 after a later profile load).
- Fader mute to all: channel volume -> 0, level kept in `muteNprevLevel`, restored on unmute.
- Cough (hold mode): 0x809 mic = 1, `MIC_INPUT_MUTE` = 1, mic routing rows keep only Sampler.
- HardTune on also sets encoder 0 mode to `03 01` (off: `01 04`). Bank switches do not touch
  the HardTune source routing; only a profile send does.
- Animation 0x816 = {enabled, mode, mod1, mod2, mod3}; mods missing from a profile keep the
  previous profile's values.
- Scribble 0x802: sub = fader, 1024 bytes = 128x64, 8 pages of 128 columns, bit n = row n,
  0 = dark. `scribbleNinverted="1"` inverts it.

Open gaps: effect key 0 (Sleep sends 2, Default 0; source attribute unknown) and the submix
(mix B) levels sent for fader channels on profile switch (inaudible with submixes off).

## GoXLR Mini (from the official app's code)

- USB product id 0x8FE4 (full-size 0x8FE0). The app compares the id literally in about 50 places;
  all but one are UI (device image, tabs, labels, firmware file `GoXLR_MINI_firmware.bin`).
- Profiles use the same `.goxlr` format and the same DCP commands. The profile filler
  (`00678c60`) and the flush (`00683aa0`) do not branch on the model, except for the animation:
  mode 4 (Ripple) becomes 5 and `enabled` becomes 0 on the Mini.
- The Mini mic EQ is the 6-band `MIC_MINI_EQ_*` set in the 0x80b float block (defaults BW 13,
  F 90/160/480/1500/4500/7800 Hz). The app ships "GoXLR mini - Condenser/Dynamic/Headset" mic profiles.
- The Mini still exposes a "Sampler" audio device; the official app keeps it routable as a bonus channel.
- POV-XLR also skips 0x802 (screens) and 0x80a/0x811 (encoder rings) on the Mini and ignores
  0x801 device errors there. These are choices for hardware the Mini does not have, not something
  the official app was seen doing.
