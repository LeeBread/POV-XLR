# GoXLR App v1.6.4: profile data model and value encodings (profile -> device)

Scope: the schema of `profile.xml` (inside `.goxlr` ZIPs), `.goxlrMicProfile` and `.preset`, and how the
app turns XML values into device units before calling `FUN_00692d40(cmd, sub, data, len, ...)`.
Command payload framing is mapped by another agent. This file covers the model and the value encodings.

Sources:
- User files: 6 profiles, 8 mic profiles, 7 presets, copied to `findings/samples/` (originals untouched).
- Per-attribute value ranges across all of them: `findings/samples/attribute_value_ranges.txt`, produced by `aggregate_attributes.py`.
- Code: `dump/decomp_all.c`, `dump/strings_xrefs.txt`, plus static byte reads of `GoXLRApp.exe` (constants,
  jump tables, and immediates the decompiler dropped). The exe was never run.

Labels: **OBSERVED** = seen directly in code, data or files (address cited). **INFERRED** = deduced, needs a
hardware or capture check. **UNKNOWN** = not resolved.

Note on the decompile: in most JUCE call sites Ghidra dropped the pushed string arguments, for example
`FUN_0057da80()` (String ctor) and `FUN_0057e5a0()` (String::indexOf). I recovered them by scanning the
function bytes for `push imm32`, `mov [reg],imm32` and `mov [ebp+x],imm32` that point at strings
(scripts: `scratchpad/pm/pmscan.py`, `pmpush.py`). Pairing names with values below relies on that byte
order and the matching assignment order in the decompile. The pairing is consistent everywhere I checked:
`MIC_EQ_*_F` defaults match a log formula, and the button indices match the 24-byte state array.

---

## 0. Key code locations (device-manager object, `this` = DeviceController-like class)

| Address | Role |
|---|---|
| `00687c00` | Constructor. Builds every name->ID map (section 9): effect keys, button indices, channel IDs, Mini mic keys, offStyle and fader-display enums |
| `00678c60` | ValueTree property-changed listener. Converts XML attribute changes into device state or queues |
| `00683880` | `queueEffectParam(key, value)` -> array at `this+0xf0/+0xf8` of `{u32 key; i32 value}`, flushed with **0x801** |
| `00683850` | `queueMicParam(key, value)` -> map at `this+0xb20`, flushed with **0x80b** by `00686c40` |
| `00683aa0` | Flush or dispatch: sends every dirty block (0x805, 0x809, 0x806, 0x801, 0x80b, 0x802, 0x811, 0x808, 0x814, 0x80a, 0x816, 0x803, 0x804, 0x818, 0x817) |
| `00683080` | Routing-matrix writer (input name + "ToX" -> cell in the 18x13 matrix) |
| `0067d7d0` | Colour writer (element + colourN -> slot in the 130-entry colour map) |
| `0067e170` | Button-state writer (state/offStyle/blink -> byte in the 24-byte state array) |
| `00682eb0` | HARDTUNE_SOURCE -> routing column 12 |
| `0077f2d0` | Mute-to-X: ANDs routing cells |
| `00685140` | Mute handler (MIC_INPUT_MUTE) |
| `006774a0` | Gate attenuation % -> dB table |
| `00684490` | Mute Function string -> enum |

---

## 1. File containers

### 1.1 `.goxlr` profile (OBSERVED)
A ZIP holding `profile.xml` plus `scribble1.png` .. `scribble4.png` (256x128, RGBA, 8-bit; these are the
rendered scribble previews). The XML root is `<ValueTreeRoot version=".." loudness="100" device="36832">`, which is a JUCE ValueTree in XML form.
- `version`: "1", "2" and "3.0" all occur. Newer files add attributes, for example `coughButtonIsOn`, `mod2`/`mod3`, `PITCH_SHIFT_INST_RATIO` and `FaderMeterNDisplay`.
- `device="36832"` = 0x8FE0. `AppTree/@ConnectedDeviceID` holds the same value. 0x8FE0 is the full-size GoXLR (OBSERVED: `FUN_00677460` tests `lastConnectedProdID == 0x8fe0`). 0x8FE4 is treated as the Mini (OBSERVED special case in the animation handler, `00678c60` ~line 1260). INFERRED that 0x8FE4 = Mini.
- `loudness`: always 100. Never sent anywhere I found (UNKNOWN).

### 1.2 `.goxlrMicProfile` (OBSERVED)
`<MicProfileTree>` with three children: `dspTreeMicProfile`, `setupTreeMicProfile` and `micProfileUIMicProfile`.

### 1.3 `.preset` (OBSERVED)
The root element is the preset name with spaces turned into `_`, carrying `name="..."`. It has seven children:
`reverbEncoder`, `echoEncoder`, `pitchEncoder`, `genderEncoder`, `megaphoneEffect`, `robotEffect` and `hardtuneEffect`.
Each one is one preset slot holding the same attributes as `<xxxpresetN>` in a profile (section 7).
Built-in presets are also embedded as XML strings in the exe (`009c3770`, `00c4dc08`, ...).

---

## 2. Profile element tree and attribute catalogue

Common per-button attribute pattern (prefix = element name, e.g. `mute1`):
`<P>selected` (0/1, UI selection), `<P>state` (0/1, or "Empty" for sample pads), `<P>offStyle`
(DIMMED | COLOUR2 | DIMMEDCOLOUR2; OFF exists in code), `<P>colour0` / `<P>colour1` (and sometimes
`<P>colour2`): hex AARRGGBB strings, `<P>velocity` (always 127, apparently unused), `<P>blink` (0/1),
`colorGroup` (UI grouping: muteGroup, faderGroup, encoderGroup, effectsGroup, samplesGroup).

| Element | Attributes (observed values across the user's files) | Meaning |
|---|---|---|
| `browserPreviewTree` | playing=0, playToggle=0, file="", currentRelativeTime=0, …offStyle | Sample-browser preview state (UI only) |
| `mixRoutingTree` | headphone, lineout, chat, sampler, stream = 1; headphoneMix=1 (older files) | Output enable flags. UNKNOWN effect on device |
| `submixerTree` | submixMode 0/1; xLevel 0..255 (sampleLevel up to 130 seen); lineOutLevel/headphoneLevel 0 | "Mix B" levels (submix). See section 3 |
| `submixerTree/monitorTree` | monitoredOutput=0, headphoneMix=1, xToHP=8192, headphone=0 | Which mix is monitored on headphones. Routing values for the HP monitor |
| `submixerTree/linkingTree` | xLinked=1, xRatio=1.0 (0.97998 seen) | Submix level linked to the main mix by a ratio |
| `mixerTree` | lineOutLevel, headphoneLevel, mic2headphoneSubLevel (0..255); micLevel..sampleLevel 0..255; 40 routing cells `<in>To<out>` = 8192 or 0; MiniLockFadersToLabels=0; mixerTreeoffStyle | Main mix volumes and the routing matrix |
| `selectedContext` | numselected, selectedID, selectedSampleStack (sampleStackA/C), selectedEffectBank (effects1/effects5) | Active sampler bank and effect bank |
| `muteChat` | coughButtonToggleSetting 0, coughButtonMuteSourceSelection 0, coughButtonIsOn 0, blink, muteChat{selected,state,offStyle,colour0,colour1,velocity} | Cough (mic mute) button |
| `mute1..4` | muteNFunction ("All"; code also accepts ToStream/ToVoiceChat/ToPhones/ToLineOut), muteNprevLevel 0..255, state, colours, blink | Fader mute buttons |
| `FaderMeter0..3` | FaderMeterNlistIndex (0,1,2,3,6), FaderMeterNcolour0/1, FaderMeterNDisplay (TWO COLOR / GRADIENT; code also has METER / GRADIENT_METER), offStyle | Fader channel assignment and meter style |
| `scribble1..4` | iconFile ("", mic.png, music.png, person.png, level.png, scale.png, "letter A.png"...), string0 ("", "1".."4"), string1 ("Mic", "Music", "System", "Voice Chat"), alpha (0.055..0.8), inverted 0/1, textSize 1, bitmap scribbleN.png, colour0 | Scribble-strip composition. Rendered to a bitmap |
| `animationTree` | animationMode 3/5, mod2="100.0", mod3="1" (mod1 not seen) | LED animation (section 6.4) |
| `globalColour` | globalColourcolour0 (FF0009FF, FF00FFFF, ...), globalColourcolour1=00000000, offStyle | UI "set all" colour. No device slot found (UNKNOWN) |
| `logoX` | colour0/1, state, offStyle | Logo / X LED zones |
| `swear` | colour0/1, state, offStyle | Bleep button |
| `effects1..6` | effectsNName (preset name), effectsNstate (1 = active bank), colours, offStyle, blink | Effect preset bank buttons |
| `reverbEncoder`,`echoEncoder`,`pitchEncoder`,`genderEncoder` | active_set=0, colour0/1/2, state, offStyle; children `<x>preset1..6` | Encoder knobs plus six preset slots |
| `megaphoneEffect`,`robotEffect`,`hardtuneEffect` | colour0/1, state, offStyle; HARDTUNE_SOURCE on hardtuneEffect; children `<x>preset1..6` | FX buttons plus six preset slots |
| `fxClear` | colour0/1, state, offStyle | FX on/off button |
| `sampleBankA..C` | state (active bank), colour0/1/2, offStyle | Sampler bank buttons |
| `sampleTopLeft/TopRight/BottomLeft/BottomRight/sampleClear` | state "Empty" (pads), colours; children `sampleStackA..C` (empty in every user file) | Sampler pads |
| `AppTree` | ConnectedDeviceID 36832 | |

`<xxx>preset1..6` correspond to effect banks `effects1..6`. The active bank is copied into the device params (section 7).

---

## 3. Mixer levels -> command 0x806 (channel volume)

- OBSERVED (`00678c60` ~l.1200): on `mixerTree/<x>Level` change: `channel = nameMap[x]` (section 9.4), then `volMap[channel] = (u8)atoi(value)`, and the dirty flag `this+0x29` is set.
- OBSERVED (`006863c0`): two maps (`this+0xb10` and `this+0xb18`) are flushed as `0x806, sub = ((mapIdx << 4) | channel) & 0xff, data = 1 byte value`.
  - mapIdx 0 = main mix (`mixerTree`). mapIdx 1 = submix (`submixerTree`). `00773470` / `00775d00` also send `0x806` with `sub | 0x10`. INFERRED: bit 4 selects the submix (Mix B).
- Encoding: the level is a raw 0..255 byte. No dB conversion is done in the app. `muteNprevLevel` saves the level from before the mute (0..255).
- Channel IDs (OBSERVED, `00687c00` map): mic 0, lineIn 1, console 2, system 3, game 4, chat 5, sample 6, music 7, headphone 8, mic2headphoneSub (mic monitor) 9, lineOut 10, bleep 11.
- linkingTree: `xLinked`=1 and `xRatio` float. INFERRED: submix level = main level × ratio while linked. Handled in `00776150` ("Linked", "Ratio"), not traced further.

## 4. Routing matrix -> command 0x804

- XML: `mixerTree/@<input>To<output>`. Inputs: mic, lineIn, console, system, game, chat, music, sample. Outputs: HP, Stream, Chat, Sampler, LineOut. Values seen: `8192` or `0` (chatToChat and sampleToSampler are always 0).
- OBSERVED (`00683080`): a cell write sets two u16 entries in the "desired" matrix at `this+0x31e`. The layout is `[18 rows][13 cols] u16` (26 bytes per row):
  - row = input base (L), row+1 = R. col = output base (L), col+1 = R. So L->L and R->R; no cross terms.
  - Input row base (OBSERVED, `00683080` and `0077f910`): **mic 2, lineIn 4, console 6, system 8, game 10, chat 12, music 14, sample 16**. Rows 0 and 1 are never written by the app (UNKNOWN; maybe reserved).
  - Output column base (OBSERVED, `0077f7a0`): **HP 0, Stream 2, Chat 4, Sampler 6, LineOut 8**. Columns 10 and 11 are never written (UNKNOWN). **Column 12 = HardTune key-source input** (OBSERVED, `00682eb0`; see 7.6).
- OBSERVED (`00686ac0`): each row that changed is sent as `0x804, sub = row (0..17), data = 13 × u16 LE (26 bytes)`.
- Value meaning: `8192 = 0x2000`, which reads as a Q13 gain of 1.0 (unity), and 0 = not routed. INFERRED from the HardTune code, which writes `0x1000` (0.5) for one stereo source and `0x400` (0.125) per source when source = ALL. So the cells are linear gains with 0x2000 = 1.0.
- Mute-to-output (OBSERVED, `0077f2d0`): it ANDs the routing cells of the muted channel's row for the target column: Stream col 2, Chat col 4, Phones col 0, LineOut col 8. A second copy of the matrix (`this+0x8c2`, also written by the listener) appears to be the un-muted baseline. INFERRED.
- `submixerTree/monitorTree/@xToHP` = routing for the headphone monitor when the submix is enabled. UNKNOWN which matrix columns it uses.

## 5. Faders and mute

### 5.1 Fader assignment -> 0x805
- `FaderMeterN/@FaderMeterNlistIndex` indexes into the UI list (OBSERVED string table at `006628cb`..): **0 Mic, 1 Voice Chat, 2 Music, 3 Game, 4 Console, 5 Line In, 6 System, 7 Samples, (8 Headphones)**. This matches the scribble labels in the user's profiles: listIndex 2 is labelled "Music", 1 "Voice Chat", 6 "System".
- The device needs a channel ID (section 3). INFERRED mapping listIndex -> channel: [0 mic=0, 1 chat=5, 2 music=7, 3 game=4, 4 console=2, 5 lineIn=1, 6 system=3, 7 sample=6, 8 headphones=8]. `0067f260` queues entries through `FUN_0077fed0`, an identity mapping for 0..8, 9->10, else 11.
- Flush (OBSERVED, `006865a0`): `0x805, sub = fader index 0..3, data = 4 bytes`. The first u32 is the channel. The rest is UNKNOWN (other agent).

### 5.2 Fader display style -> 0x814
OBSERVED (`00687c00` @0068a5dd..0068a6ac, immediates recovered from the bytes). `FaderMeterNDisplay` maps to a u16 LE, i.e. bytes `[gradient, meter]`:

| Display | bytes |
|---|---|
| TWO COLOR | 00 00 |
| GRADIENT | 01 00 |
| METER | 00 01 |
| GRADIENT_METER | 01 01 |

Sent as `0x814, sub = fader 0..3, 2 bytes` (`00683aa0`, struct `this+0x71c` stride 3: u16 value plus a dirty byte).

### 5.3 Mute function enum
OBSERVED (`00684490` + `006848a0`). `muteNFunction` is matched by substring:

| XML value | enum | UI text |
|---|---|---|
| All | 0 | Mute All |
| ToStream | 1 | Mute to Stream |
| ToVoiceChat ("Chat") | 2 | Mute to Voice Chat |
| ToPhones | 3 | Mute to Phones |
| ToLineOut ("Line Out") | 4 | Mute to Line Out |

How it acts (OBSERVED `00685140`, `0077f2d0`):
- Function 1..4 zeroes the routing cells of that channel for the target output (section 4).
- If the fader holds the mic, or it is the cough button (index 5), the app sends effect key `MIC_INPUT_MUTE` (0x158) = 1 when function == All and the button is on.
- Otherwise a full mute uses the channel-state command 0x809 (queue `this+0x120`, payload 1 byte). INFERRED.
- Cough button: `coughButtonToggleSetting` (hold vs toggle) and `coughButtonMuteSourceSelection` (uses the same 0..4 enum, INFERRED).

## 6. Colours, button states, animation

### 6.1 Colour value encoding
OBSERVED (`0067d7d0`): `value = getHexValue32(colourString) & 0x00FFFFFF`. Alpha is dropped. Each slot is a u32 LE inside a 520-byte (130 × 4) block at `this+0x514`, sent whole as **0x803 (len 0x208)**. On the wire that gives the byte order **B, G, R, 0x00** (INFERRED from x86 little-endian; the struct is memcpy'd).
Colour1 (the "off" colour) is written as 0 unless `offStyle` is COLOUR2 or DIMMEDCOLOUR2 (OBSERVED checks via `FUN_0081c6a0`, a String compare). Sample banks and pads check this only for colour1.

### 6.2 Colour map slot layout (OBSERVED offsets in `0067d7d0`; idx = (offset-0x514)/4)

| Slots | Element | Notes |
|---|---|---|
| 0,2,4,6 | scribble1..4 colour0 | Odd slots 1,3,5,7 never written (UNKNOWN) |
| 8,10 / 9,11 | logoX colour0 / colour1 | Each colour is written to two slots (two LED zones, INFERRED) |
| 12+2i / 13+2i | mute1..4 colour0 / colour1 | |
| 20+14i / 21+14i | FaderMeter0..3 colour0 / colour1 | Stride of 14 slots per fader. The other 12 slots per fader are never set here (UNKNOWN; maybe meter LEDs) |
| 76 | — | Never written |
| 77+2i / 78+2i | effects1..6 colour0 / colour1 | |
| 89+3i / 90+3i / 91+3i | encoder i colour1 / colour0 / colour2 (pitch 0, gender 1, reverb 2, echo 3) | Note the order: colour1 comes first |
| 101 | — | Never written |
| 102+2i / 103+2i | sampleBankA..C colour0 / colour1 | |
| 108+2i / 109+2i | sampleClear(0), TopLeft(1), TopRight(2), BottomLeft(3), BottomRight(4) colour0 / colour1 | sampleClear colour1 forced to 0 |
| 118+2i / 119+2i | megaphone(0), robot(1), hardtune(2), fxClear(3) colour0 / colour1 | |
| 126+2i / 127+2i | swear(0), muteChat(1) colour0 / colour1 | |

### 6.3 Button-state byte -> 0x808 (24 bytes at `this+0x4f2`)
OBSERVED (`0067e170` and the offStyle map recovered in `00687c00` @0068a71d..):
- Button off: byte = offStyle map: **OFF=0, DIMMED=2, COLOUR2=0, DIMMEDCOLOUR2=4**. One special case writes 2.
- Button on: byte = **1**, or **3** when blinking.
- INFERRED device semantics: 0 = show colour1 (black unless offStyle is COLOUR2), 1 = colour0, 2 = colour0 dimmed, 3 = flashing, 4 = colour1 dimmed.
- Button index = byte offset in the array (OBSERVED, `00687c00` @0068a24d..0068a598):

| idx | button | idx | button | idx | button |
|---|---|---|---|---|---|
| 0 | effects1 | 8 | sampleTopRight | 16 | hardtuneEffect |
| 1 | effects5 | 9 | mute2 | 17 | sampleBottomLeft |
| 2 | sampleBankA | 10 | effects3 | 18 | sampleClear |
| 3 | sampleTopLeft | 11 | robotEffect | 19 | mute4 |
| 4 | mute1 | 12 | sampleBankC | 20 | megaphoneEffect |
| 5 | effects2 | 13 | sampleBottomRight | 21 | fxClear |
| 6 | effects6 | 14 | mute3 | 22 | swear |
| 7 | sampleBankB | 15 | effects4 | 23 | muteChat |

### 6.4 Animation -> 0x816 (5 bytes at `this+0x730`)
OBSERVED (`00678c60` ~l.1240):
- `[0] enabled` = 1, but 0 when animationMode == 5.
- `[1] mode` = animationMode. On device 0x8FE4, mode 4 is changed to 5.
- `[2..4]` = three further animationTree attributes, read as integers. INFERRED: mod1, mod2, mod3 ("100.0" is read as 100).
- Modes 3 and 5 also mark the colour map dirty.
- Observed modes: 3 and 5. INFERRED mode 5 = none/off. Other mode names UNKNOWN.

### 6.5 Scribble strips -> 0x802
`scribbleN` attributes (icon, string0 = small number, string1 = label, inverted, alpha, textSize) are composited by the app. The profile ZIP stores 256x128 RGBA previews. `006867a0` sends a queue of `{fader, ptr, len}` as `0x802, sub = fader`. The bitmap format is UNKNOWN (other agent). The scribble colour is colour slot 2i.

## 7. Effects

### 7.1 Transport
- OBSERVED: effect parameters are queued as `{u32 key, i32 value}` (`00683880`) and sent in one **0x801** with `len = n*8` (`00683aa0` / `00686e20`).
- Negative values go through `v = (v + (int)(2^28 + 0.5)) | 0xF0000000`. The constants 2.0 and 0.5 are read from `01ee1f68` / `01ee1e40`; the pow arguments were lost. INFERRED: this is plain 32-bit two's complement for v ≥ -2^28.
- The effect key IDs are listed in section 9.1.

### 7.2 Generic pass-through (OBSERVED `00678c60` l.613-633)
For the active bank's `<x>presetN` attributes whose names start with `REVERB_`, `DELAY_`, `PITCH_`, `GENDER_`, `TRANS_`, `MEGAPHONE_`, `ROBOT_` or `HARDTUNE_`, the app does `key = effectKeyMap[name]; value = atoi(str)` (floats truncate, e.g. "3.000000" -> 3), then `queue(key, value)`.
So these values go to the device **as stored, as integers**:
- `REVERB_TYPE` 0..12 seen, `REVERB_DECAY` (77..150, and 3 in one preset), `REVERB_PREDELAY` 0..100.
- `REVERB_DIFFUSE` / `REVERB_LOCOLOR` / `REVERB_HICOLOR` / `REVERB_HIFACTOR` / `REVERB_MODSPEED` / `REVERB_MODDEPTH` -50..43, `REVERB_EARLYLEVEL` / `REVERB_TAILLEVEL` (dB, -25..0).
- `DELAY_FB_L` / `DELAY_FB_R` / `DELAY_XFB_*` 0..100, `DELAY_TIME_L` / `DELAY_TIME_R` ms (110..500), `DELAY_TEMPO` BPM, `DELAY_DIV_*` 9..18, `DELAY_FB_CONTROL` 0..55, `DELAY_SOURCE` 0/1, `DELAY_FILTER_STYLE` 0.
- Megaphone `TRANS_*` (HP 50..123, LP 189..238, PRESENCE_FC 135..174, ...).
- Robot `ROBOT_*` (VOCODER freq 87..240, gains -10..12, BW 0..32, `GATE_THRESHOLD` -36 dB, `DRY_MIX` -6).
- HardTune: `HARDTUNE_AMOUNT` 53..100, `HARDTUNE_WINDOW` 20..60, `HARDTUNE_RATE` 20..100, `HARDTUNE_SCALE` 5, `HARDTUNE_KEYSOURCE` 0, `HARDTUNE_PITCH_AMT` 0.
- UNKNOWN: the device-side physical meaning of the index-style params (REVERB_TYPE, DELAY_DIV, TRANS_DIST_TYPE, TRANS_PRESENCE_FC/BW, the robot FREQ units).
- `*_STYLE` attributes (REVERB_STYLE, DELAY_STYLE, PITCH_STYLE, GENDER_STYLE, MEGAPHONE_STYLE, ROBOT_STYLE, HARDTUNE_STYLE) are UI presets: 0..5 for reverb/echo/megaphone, 0..2 for the others. Only `MEGAPHONE_STYLE` has a device key (0x3a).
- `DELAY_TIME` and `DELAY_SOURCE` (tempo sync) get extra handling in `00678c60` that I did not trace (UNKNOWN).

### 7.3 Encoder knobs (OBSERVED `00678c60` ~l.700-990 and l.1370-1590; constants read from the exe)
- Reverb and echo amount: `REVERB_OUT_LEVEL` (key 0x76) and `DELAY_OUT_LEVEL` (key 0x75) = `knob == 0 ? -36 : round(knob * 7/6 - 28)` dB. Constants: -36.0 (`01ee27e8`), 1.1666667 (`01ee1ef8`), 28.0 (`01ee2050`).
  - The knob comes from `REVERB_KNOB_POSITION` / `DELAY_KNOB_POSITION` (0..21 seen). INFERRED range 0..24, where 24 gives 0 dB.
- Gender: `GENDER_AMOUNT` (key 0x60) = `round(GENDER_KNOB_POSITION * GENDER_RANGE / 24)`. Divisor 24.0 from `01ee2038`. GENDER_RANGE is 12, 25 or 50.
- Pitch: `PITCH_SHIFT` (key 0x5d) = `round(PITCH_KNOB_POSITION * PITCH_RANGE / 24)`. PITCH_RANGE is 12 or 24. Knob values seen: -14, 0, 12.
  - When HardTune is enabled, the encoder detent sent to the device is `knob/12` (C truncation, `(c/'\f')` in the decompile). A flag is also set if PITCH_RANGE == 12 (12.0 from `01ee2008`).
- INFERRED: knob positions are signed steps where ±24 = ±full range.
- Encoder position -> **0x80a**, `sub` = encoder (pitch 0, gender 1, reverb 2, echo 3), 1 signed byte (`this+0x50a + 2*i`).
- Encoder mode -> **0x811**, `sub` = encoder, 2 bytes (OBSERVED `00683aa0`):
  - Defaults: pitch `[1,4]`, gender `[1,4]`, reverb `[0,2]`, echo `[0,2]`.
  - Pitch with HardTune on: `[3, 1]` if range == 12, else `[3, 2]`. Off: `[1, 4]`.
  - INFERRED meaning: `[mode, step/resolution]`.

### 7.4 PITCH_SHIFT_THRESHOLD / PITCH_SHIFT_INST_RATIO
These pass through (keys 0x159 / 0x167). Values seen: -36 or -26 (dB) and 100.0.

### 7.5 FX buttons, BLOCK_* keys and fxClear
`0067e170` sets `BLOCK_MEGAPHONE` (0xd7), `BLOCK_ROBOT` (0x14e), `BLOCK_HARDTUNE` (0xd8), `BLOCK_REVERB` (0xd6), `BLOCK_DELAY` (0xd5), `BLOCK_PITCH` (0x151) and `BLOCK_GENDER` (0x150) from the button states (`megaphoneEffectstate`, `fxClearstate`, ...).
- Value polarity UNKNOWN: it may be 1 = enabled or 1 = bypass. Needs a capture.

### 7.6 HARDTUNE_SOURCE -> routing column 12 (OBSERVED `00682eb0`)
- `ALL`: music, game, lineIn and system L and R rows get 0x400 in col 12.
- `MUSIC` / `GAME` / `LINEIN` / `SYSTEM`: that source's L and R rows get 0x1000 in col 12; the others get 0.

### 7.7 Effect banks
`effectsN/@effectsNName` names the `.preset` loaded into bank N, and `effectsNstate = 1` marks the active bank. `selectedContext/@selectedEffectBank` mirrors it. On a bank change, the `<x>presetN` attributes for that bank are pushed through 7.2 and 7.3.

## 8. Mic profile -> device

### 8.1 Setup tree (OBSERVED `00678c60` l.1804-1868, `00683aa0`, `00685e80`, `00685f60`, `00686040`)
- `MIC_TYPE`: 0 = Dynamic (XLR), 1 = Condenser (XLR, +48 V), 2 = Headset/TRS (3.5 mm jack). Confirmed by the user's "GoXLR - Dynamic/Condenser/Headset" profiles.
  - Sent as `0x80b {key = 0 (map 1 - 1), value}` with **2 remapped to 0** (OBSERVED: `if (v==2) v=0`).
- Gains: `DYNAMIC_MIC_GAIN` (key 1), `CONDENSER_MIC_GAIN` (key 2), `TRS_MIC_GAIN` (key 3). Each is sent as `0x80b {key, i32 raw}`. Only the gain for the selected type is sent: type 0 -> dynamic, 1 -> condenser, 2 -> all three.
  - Encoding: **dB as 16.16 fixed point** (INFERRED; every value is an integer multiple of 65536). Examples: 1310720 = 20 dB, 1966080 = 30, 2686976 = 41, 3276800 = 50.
  - The 0x80b payload is `{u32 key, u32 value}` (8 bytes). The key is `map[name] - 1`.

### 8.2 DSP tree, full-size (0x801 effect keys; section 9.1) (OBSERVED `00678c60` l.1280-1360)
- Generic: `value = atoi(attr)` (so "-9.000000" -> -9) -> `queue(key, value)`.
- **EQ frequency `MIC_EQ_<band>_F`**: `round(24 * log2(f / 20))`.
  - OBSERVED: `x = log2(...)` via CRT `FUN_00600cbb(x, -1)`, `* 24.0` (`01ee2038`), rounded with the 1.5·2^52 trick (`01ee2448`).
  - The /20 is INFERRED from the default table in `00687c00`, which holds exactly these codes: 31.5 Hz -> 16, 63 -> 40, 125 -> 63, 250 -> 87, 500 -> 111, 1k -> 135, 2k -> 159, 4k -> 183, 8k -> 207, 16k -> 231. Each octave is 24 steps (1/24 octave resolution).
  - Freqs in user files: 30..16000 Hz.
- EQ gain `MIC_EQ_*_GAIN`: integer dB (-9..7 seen). EQ BW keys exist (`*_BW`, default 16) but are not in profiles.
- Gate:
  - `MIC_GATE_THRESOLD` (sic): dB (-50, -46). Device default -30.
  - `MIC_GATE_ATTEN` %: converted by `FUN_006774a0` (OBSERVED, bytes decoded): `pct > 99 ? -61 : table[(int)(pct*0.24)]`, with table @`01ec2fb8` = `[-6,-7,-8,…,-28,-30]` (dB). Examples: 52 % -> -18 dB, 80 % -> -25, 100 % -> -61.
  - `MIC_GATE_ATTACK` / `MIC_GATE_RELEASE` are indices; the UI slider range is 0..45 (`01ee2df0`). `MIC_GATE_ENABLE` 0/1. `MIC_GATE_MODE` (device default 2, not in files).
  - `MIC_GATE_MACRO_AMOUNT` (15/22) is the simple-mode macro and has no device key. The UI derives threshold, atten, attack and release from it (`0062b340`).
- Compressor:
  - `MIC_COMP_THRESHOLD` dB (0..-23), `MIC_COMP_MAKEUPGAIN` dB (0..11).
  - `MIC_COMP_RATIO` index, slider 0..14 (`01ee2dc0`; values 9 and 11 seen). `MIC_COMP_ATTACK` and `MIC_COMP_RELEASE` are indices, slider 0..19 (`01ee2dd0`).
  - `MIC_COMP_SELECT` = 1 (key 0x14b). `MIC_DYN_COMP_AMOUNT` key 2.
  - The UI ms/ratio label tables were not recovered (UNKNOWN).
- `MIC_DEESS_AMOUNT` % (25/40). `BLEEP_LEVEL` key 0x73 (device default -9 dB? INFERRED from the Mini default table). `MIC_SUBMIX_BOOL` key 0x161.
- Simple-mode macros (`MIC_BASS_MACRO`, `MIC_MID_MACRO`, `MIC_TREBLE_MACRO`, `MIC_COMP_MACRO`) are UI-only. They drive the per-band gains (`0062c6a0`, `0062a920`).
- `micProfileUIMicProfile`: `eqAdvanced`, `compAdvanced`, `gateAdvanced`, `eqFineTuneEnabled` (0/1) are UI mode flags only ("simple" vs "advanced").

### 8.3 Mini (0x8FE4) path
Mini DSP params use the 0x80b map with packed keys (section 9.3). Values are **IEEE-754 float bits** (`FUN_004e8150` returns the XMM0 float unchanged; OBSERVED). `MIC_MINI_EQ_*_F` is in Hz (defaults 90/160/480/1500/4500/7800). The user's device is full-size, so this path is listed for completeness.

## 9. Numeric enumerations (OBSERVED, `00687c00`; names recovered from string xrefs in address order and paired with the decompile assignments)

### 9.1 Effect / DSP keys (0x801 `key`)
```
REVERB_OUT_LEVEL 0x76  REVERB_TYPE 0x2e  REVERB_DECAY 0x2f  REVERB_PREDELAY 0x30  REVERB_DIFFUSE 0x31
REVERB_LOCOLOR 0x32  REVERB_HICOLOR 0x33  REVERB_HIFACTOR 0x34  REVERB_MODSPEED 0x35  REVERB_MODDEPTH 0x36
REVERB_EARLYLEVEL 0x37  REVERB_TAILEVEL 0x38 (sic; XML uses REVERB_TAILLEVEL!)  REVERB_DRYLEVEL 0x39
DELAY_OUT_LEVEL 0x75  DELAY_SOURCE 0x1e  DELAY_TEMPO 0x1f  DELAY_DIV_L 0x20  DELAY_DIV_R 0x21
DELAY_TIME_L 0x22  DELAY_TIME_R 0x23  DELAY_FB_L 0x24  DELAY_FB_R 0x25  DELAY_XFB_L_R 0x26
DELAY_XFB_R_L 0x27  DELAY_FB_CONTROL 0x28  DELAY_FILTER_STYLE 0x2a
PITCH_SHIFT 0x5d  PITCH_SHIFT_THRESHOLD 0x159  PITCH_SHIFT_INST_RATIO 0x167  GENDER_AMOUNT 0x60
MEGAPHONE_STYLE 0x3a  TRANS_DIST_AMT 0x3c  TRANS_HP 0x3d  TRANS_LP 0x3e  TRANS_PREGAIN 0x3f
TRANS_POSTGAIN 0x40  TRANS_DIST_TYPE 0x41  TRANS_PRESENCE_GAIN 0x42  TRANS_PRESENCE_FC 0x43
TRANS_PRESENCE_BW 0x44  TRANS_BEATBOX_ENABLE 0x45  TRANS_FILTER_CONTROL 0x46  TRANS_FILTER 0x47
TRANS_DRIVE_POT_GAIN_COMP_MID 0x48  TRANS_DRIVE_POT_GAIN_COMP_MAX 0x49
HARDTUNE_KEYSOURCE 0x59  HARDTUNE_AMOUNT 0x5a  HARDTUNE_WINDOW 0x5b  HARDTUNE_RATE 0x5c
HARDTUNE_SCALE 0x5e  HARDTUNE_PITCH_AMT 0x5f
ROBOT_DRY_MIX 0x14d  ROBOT_SYNTHOSC_PULSEWIDTH 0x146  _WAVEFORM 0x147  _PITCHBEND 0x148  _DETUNE 0x149
_GAIN 0x14a  _LEADMIX 0x153  _CARRIERMIX 0x154  _RESOLUTION 0x155  _ESSLEVEL 0x156
ROBOT_VOCODER_LOW_FREQ 0x133 _LOW_GAIN 0x134 _LOW_BW 0x135  _MID_FREQ 0x139 _MID_GAIN 0x13a _MID_BW 0x13b
_HIGH_FREQ 0x136 _HIGH_GAIN 0x137 _HIGH_BW 0x138  ROBOT_VOCODER_GATE_THRESHOLD 0x157
BLOCK_HARDTUNE 0xd8  BLOCK_DELAY 0xd5  BLOCK_REVERB 0xd6  BLOCK_MEGAPHONE 0xd7  BLOCK_ROBOT 0x14e
BLOCK_GENDER 0x150  BLOCK_PITCH 0x151  MIC_INPUT_MUTE 0x158
MIC_EQ_31.5HZ  F/GAIN/BW 0x126/0x127/0x128    MIC_EQ_63HZ  0xf8/0xf9/0xfa
MIC_EQ_125HZ   0x113/0x114/0x115              MIC_EQ_250HZ 0x129/0x12a/0x12b
MIC_EQ_500HZ   0x116/0x117/0x118              MIC_EQ_1KHZ  0x11d/0x11e/0x11f
MIC_EQ_2KHZ    0x12c/0x12d/0x12e              MIC_EQ_4KHZ  0x120/0x121/0x122
MIC_EQ_8KHZ    0x109/0x10a/0x10b              MIC_EQ_16KHZ 0x12f/0x130/0x131
MIC_BASS_F 0xf5 MIC_BASS_GAIN 0xf6  MIC_TREBLE_F 0x10c MIC_TREBLE_GAIN 0x10d
MIC_COMP_SELECT 0x14b  MIC_DYN_COMP_AMOUNT 0x2  MIC_COMP_THRESHOLD 0x13d  MIC_COMP_RATIO 0x13c
MIC_COMP_ATTACK 0x13e  MIC_COMP_RELEASE 0x13f  MIC_COMP_MAKEUPGAIN 0x140  MIC_GATE_AMOUNT 0x14f
MIC_GATE_THRESOLD 0x11  MIC_GATE_MODE 0x10  MIC_GATE_ATTACK 0x16  MIC_GATE_RELEASE 0x17
MIC_GATE_ENABLE 0x14  MIC_GATE_ATTEN 0x15  MIC_DEESS_AMOUNT 0xb  BLEEP_LEVEL 0x73  MIC_SUBMIX_BOOL 0x161
```
Caveat: the map spells the key `REVERB_TAILEVEL`, but profiles and presets use `REVERB_TAILLEVEL`. If the lookup is by exact name, the tail level would never be found. UNKNOWN whether the app ever sends it; check with a capture.

### 9.2 Device defaults / Mini default table (first map in `00687c00`)
Full-size EQ defaults: gain 0, BW 16, F codes 16, 40, 63, 87, 111, 135, 159, 183, 207, 231.
Mini EQ defaults: BW 13, F = 90, 160, 480, 1500, 4500, 7800 Hz.
Other defaults: MIC_MINI_COMP_SELECT 1, comp params 0, GATE_THRESOLD -30, GATE_MODE 2, GATE_RELEASE 38, GATE_ENABLE 1, GATE_ATTEN -61, DEESS 50, BLEEP_LEVEL -9.

### 9.3 Mic-parameter keys (0x80b; the sent key is map value - 1 for the first four)
`MIC_TYPE` 0, `MIC_GAIN_DYNAMIC` 1, `MIC_GAIN_CONDENSER` 2, `MIC_GAIN_TRS` 3 (map values 1..4). The `CHAT_COMP_*` keys are 0 (unused).
Mini packed keys (format looks like `0xBBPPCC`):
- MINI_EQ 90/250/500: F/GAIN/BW = 0x40001/2/3, 0x40004/5/6, 0x40007/8/9.
- MINI_EQ 1K/3K/8K: 0x50001/2/3, 0x50004/5/6, 0x50007/8/9.
- GATE THRESOLD/ATTACK/RELEASE/ATTEN = 0x30201 / 0x30401 / 0x30601 / 0x30901.
- COMP THRESHOLD/RATIO/ATTACK/RELEASE/MAKEUPGAIN = 0x60201 / 0x60301 / 0x60401 / 0x60601 / 0x60701.
- BLEEP_LEVEL = 0x70101.
Whether these packed keys also get the -1 is UNKNOWN.

### 9.4 Channel IDs (0x806 sub, 0x805 payload, 0x809 sub)
mic 0, lineIn 1, console 2, system 3, game 4, chat 5, sample 6, music 7, headphone 8, mic monitor (mic2headphoneSubLevel) 9, lineOut 10, bleep 11.

### 9.5 Element group indices (used for colour, fader, encoder and scribble indexing)
- scribble1..4 = 0..3, mute1..4 = 0..3, FaderMeter0..3 = 0..3, effects1..6 = 0..5.
- pitchEncoder 0, genderEncoder 1, reverbEncoder 2, echoEncoder 3.
- sampleBankA..C = 0..2. sampleClear 0, TopLeft 1, TopRight 2, BottomLeft 3, BottomRight 4.
- megaphone 0, robot 1, hardtune 2, fxClear 3. swear 0, muteChat 1.

### 9.6 Button indices (0x808 byte offset)
See section 6.3.

## 10. Sampler (host-side)
- Pads `sampleTopLeft`, `sampleTopRight`, `sampleBottomLeft`, `sampleBottomRight` and `sampleClear` each contain `sampleStackA..C`, one per bank. All of these are empty in the user's files. The code shows the per-stack schema: `track_N` children with track file, StartPosition, EndPosition, StartFadePosition, EndFadePosition and NormalizedGain (strings around `0063e730` and `00632bb0`, plus "sampleTable.json").
- `playbackMode` ∈ {Play-Next, Play-Stop, Play-Fade, Stop On Release, Fade On Release} and `playOrder` ∈ {Sequential, Random} (OBSERVED string table `00645e21`..`00645e8d`). INFERRED that indices follow that order.
- INFERRED: samples are played by the PC app into the "Sample" USB channel. The device only sees pad button states (6.3), pad colours (6.2) and the sample channel's volume and routing. No sample data is sent to the device in any code path I traced.

## 11. Biggest gaps / UNKNOWNs
1. The device meaning of index-valued effect params: REVERB_TYPE, DELAY_DIV_*, TRANS_DIST_TYPE, TRANS_PRESENCE_FC/BW, the robot FREQ/BW units, HARDTUNE_SCALE/KEYSOURCE. They are sent raw; their physical units need capture or DSP documentation.
2. Compressor ratio, attack and release, and gate attack and release: the index -> ms or ratio label tables were not found. The slider ranges are 0..14 for ratio, 0..19 for comp attack/release and 0..45 for gate attack/release.
3. BLOCK_* polarity. MIC_GATE_MODE semantics. BW encoding (default 16 full-size, 13 Mini).
4. `REVERB_TAILEVEL` vs `REVERB_TAILLEVEL` name mismatch: may be a real app bug that leaves tail level unsent.
5. Colour slots 1,3,5,7 (scribble odd slots), 76, 101, and 12 of every 14 fader slots.
6. Routing rows 0/1 and columns 10/11. The submix monitor (`monitorTree xToHP`) mapping. The linkingTree ratio math. `mixRoutingTree` flags.
7. 0x805 bytes 1..3, 0x802 bitmap format, 0x817 (8 bytes at `this+0xb00`), 0x818 (1 byte). Payload framing is left to the other agent.
8. animationTree mod1/mod2/mod3 order and the animation mode names. globalColour has no device slot.
9. listIndex -> channel mapping (INFERRED from UI order and labels). It needs a capture to confirm.
10. The divisor of 20 in the EQ frequency formula is inferred from the defaults, because the log2 argument was dropped by the decompiler. Rounding is to nearest.
