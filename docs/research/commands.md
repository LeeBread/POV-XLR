# GoXLR App v1.6.4: DCP command reference

Source: Ghidra 12.1.4 decompilation (`dump/decomp_all.c`) and `dump/strings_xrefs.txt`. Static analysis only.
Two notes on evidence:

- **OBSERVED** means the claim is read directly from the cited function.
- **INFERRED** means it is reasoned from context, and the reasoning is given.

Ghidra frequently drops stack arguments on `__thiscall` calls and on JUCE `String` constructors (`FUN_0057da80()` with no args). When a string argument was lost, string order was rebuilt from `strings_xrefs.txt` reference addresses, which follow code order. That method is noted wherever it was used.

Conventions:

- `cmd` is the 12-bit "category" field and `sub` is the 12-bit "index" field of DCP word0: `(cmd&0xfff)<<12 | (sub&0xfff)`.
- All multi-byte fields are little-endian.
- The "sync object" is the class whose vftables are set in its constructor `FUN_00687c00`: `ControlValueChangeListener`, `InteractiveDeviceImageConsumer`, `MixerListener`. It keeps dirty flags at `+0x21..+0x38` and flushes them in `FUN_00683aa0`. Its `+0x74` field points to `MainContentComponent`, and `MainContentComponent+0x184` is the device handle checked before every send.

---

## 0. Summary table

| cmd | sub | payload (host→dev) | reply | meaning | senders (OBSERVED) |
|---|---|---|---|---|---|
| 0x000 | 0 | none | none | DCP reset / sequence reset (sent with vendor req 1 instead of 2 when driver protocol >1) | 006217d0, 0061fa22 |
| 0x000 | 1 | u16 category | u8 bool | `supports_dcp_category(cat)` | 0061f8b0 (called for cat 1..4) |
| 0x000 | 2 | none | 0x70 bytes | DICE "system info" | 0061f4e0 |
| 0x001 | 0 | none | 4 bytes | peaks caps | 0061f4e0 |
| 0x002 | 0 | none | 8 bytes | mixer caps | 0061f4e0 |
| 0x003 | 0 | none | 12 bytes | router caps | 0061f4e0 |
| 0x004 | 0 | none | 16 bytes | NVM caps (total size, segment count, ...) | 0061f4e0 |
| 0x004 | 1 | u32 segIdx | 0x18 bytes | NVM segment info | 0061f4e0 |
| 0x004 | 2 | u32 seg, u32 0 | none | NVM erase segment | 0061f2f0 |
| 0x004 | 3 | u32 seg, u32 countdown | u8 progress (0xFF = done) | NVM erase progress poll | 0061f2f0 |
| 0x004 | 4 | u32 seg, u32 offset, u32 0, data[] | none | NVM write chunk | 0061ee90 |
| 0x004 | 6 | u32 seg, u32 offset, u32 crcSeed, u32 len | u32 crc, u32 lenDone | NVM CRC32 | 0061f100 |
| 0x800 | 0 | none | 12 bytes: u32 buttons, u8[4] encoders, u8[4] faders | poll button, encoder and fader state | 00724b30, 0067f6e0 |
| 0x801 | 0 | N × {u32 paramId, i32 value} | none | set effect/DSP parameters (batch) | 00683aa0, 00686e20 |
| 0x802 | scribble 0..3 | 1024 bytes 1bpp bitmap | none | scribble-strip image | 006867a0 |
| 0x803 | 0 | 0x208 bytes = 130 × u32 0x00RRGGBB | none | full colour map | 00683aa0, 00686ff0 |
| 0x804 | row 0..17 | 13 × u16 (26 bytes) | none | routing matrix row (one input channel L or R) | 00686ac0 |
| 0x805 | fader 0..3 | u32 channelId | none | fader channel assignment | 006865a0 |
| 0x806 | `(mix<<4) \| channelId` | u8 volume 0..255 | none | channel volume (mix A = 0, mix B / submix = 1) | 006863c0, 00773260 ×2, 00773470, 00775d00 |
| 0x808 | 0 | 24 × u8 button LED states | none | all button LED states | 00683aa0, 00686200 |
| 0x809 | channelId | u8 bool | none | channel mute state | 00683aa0, 00685ca0 |
| 0x80a | encoder 0..3 | u8 position | none | set encoder (knob) LED-ring position | 00683aa0, 006862d0 |
| 0x80b | 0 | N × {u32 key, i32 value} | none | set mic parameters (type, gains, mini EQ, gate, comp, bleep) | 006839a0, 00683aa0 ×2, 00685e80, 00685f60, 00686040, 00686120, 00686c40 |
| 0x80c | 0 | none | u16 (2 bytes) | read mic input level (meter) | 00677280, 00687af0 |
| 0x80f | 0 | none | 0x18 bytes | hardware/firmware version block (firmware, DICE, FPGA) | 00724aa0, 00727230, 007272b0, 00727360, 0077b610 |
| 0x80f | 1 | none | 0x30 bytes ASCII | serial number string | 007271a0 |
| 0x810 | 0/1/2/3/4 | none | u32 status (0 = OK) | firmware-update state machine (begin, verify, abort, install, finish) | 0077bfb0 via 00727410 |
| 0x810 | 5 | none | 0x18 bytes (status at +8, total at +0x10, done at +0x14) | firmware-update progress poll (`DCPPollTask`) | 00506050 ×2 |
| 0x811 | encoder 0..3 | u8 mode, u8 steps | none | encoder ring mode | 00683aa0 ×2, 00685c30, 00685e00 |
| 0x814 | fader 0..3 | 2 bytes (style code) | none | fader LED display style (TWO COLOR / GRADIENT / METER / GRADIENT_METER) | 00683aa0, 00685d90 |
| 0x816 | 0 | 5 bytes {enabled, mode, mod1, mod2, waterfall} | none | lighting animation | 00683aa0, 00686f20 |
| 0x817 | 0 | 8 bytes (u64 from sync+0xb00) | none | submix / mix-routing assignment (INFERRED) | 00683aa0, 00685b60 |
| 0x818 | 0 | 1 byte | none | monitored / headphone mix selector (INFERRED) | 00683aa0, 00685bd0 |

Call-site count:

- `FUN_00692d40`: 51 textual call lines, plus the wrapper `FUN_00727410`, which is called 7 times from `FUN_0077bfb0`.
- `FUN_0061f960`: 13 call lines across 6 functions (`0061ee90`, `0061f100`, `0061f2f0`, `0061f4e0`, `0061f8b0`, and the reset path in `006217d0`/`0061fa22` through `FUN_0061fb60`).

Every line is covered below. `FUN_00727410(this, cmd, sub, data, len, out, outLen)` is the only other wrapper (OBSERVED): it checks `this+0x184` (device present) and forwards to `FUN_00692d40`. No other function calls `FUN_0061fb60` (OBSERVED: callers are only `0061f960`, `0061fa22` and `006217d0`).

---

## 1. Transport details (supplements "already established")

- **OBSERVED, `006217d0` (`tcat::dice::TUsbDevice` ctor).** The app talks through the TUSBAudio driver API table (`param_2` function-pointer table), not raw WinUSB:
  - `+0x48` open
  - `+0x58` get device id string (used to build mutex `Global\TCAT.Dice.Mutex.<id>`)
  - `+0x68` register for events
  - `+0x6c` read notification
  - `+0xcc` vendor transfer IN
- **OBSERVED, DCP global data.** `vtable+0x18` → `FUN_00621560` does vendor IN request **0**, length 0x18, `wIndex = *(u16*)(this+0x120)` (audio control interface). The data must start with `u32 0x04061973, u32 0x18101966`. Otherwise it throws "DCP global data is wrong size/corrupt".
- **OBSERVED, `FUN_0061fb60` reset path.** For cmd 0/sub 0, if `vtable+8()` (driver/protocol version) returns more than 1, it sends **vendor request 1 with no data** instead of request 2.
- **OBSERVED, `FUN_0061fb60` request/reply sequence:**
  1. `vtable+0x10` (reset event).
  2. Send (request 2).
  3. `vtable+0xc` (wait for "response ready" event).
  4. Read (request 3).
  5. The reply length must equal `0x10 + hdr.len`. word0 and seq must match, and `len <= *outLen`. Otherwise error codes 5, 10 or 15 are thrown, matching the strings "DCP invalid response sequence" etc.
- **OBSERVED, `006217d0`.** Timeouts are initialised as `param_1[0x36]=200`, `param_1[0x37]=3000`. INFERRED: these are ms timeouts for the response event.
- **OBSERVED, `FUN_006212b0`, interrupt / notification channel.** A thread waits on the notification event, then calls driver `+0x6c` (read 0x40-byte buffer). It accepts a notification only if type == 100, len == 6 and byte0 == 1. Then:
  - `w = u16(bytes[4..5])<<16 | u16(bytes[2..3])`.
  - If **bit 0** of `bytes[2]` is set → `SetEvent(param_1[0x42])`, the "DCP response ready" event that `FUN_0061fb60` waits on.
  - Else if `w & 0xFFE00000` is non-zero → `vtable+0x20(w)`, the app-level event.
- **OBSERVED, `FUN_00692f40` / `FUN_00695a80`.** The app-level handler ORs `w` into `device+0x2c` under the critical section at `+0x30`. If the previous value was 0, it posts a JUCE action message `"user:"` to `MainContentComponent` (handled in `FUN_00724b30`).
- **OBSERVED, `FUN_00692d40`.** Takes the critical section at `this+0x5c` and only sends if `this+0x50 != 0`. `FUN_00692eed` (tail) leaves the section and does error handling. The "DCP Error ... update your firmware" dialog comes from `FUN_00692db1`.

---

## 2. Connect / initialisation sequence

**Driver level. OBSERVED order inside `FUN_006217d0` → `FUN_0061f4e0`:**

1. Open the device (driver `+0x48`) and start the notification thread `FUN_006212b0`.
2. Get the device id string and create the named mutex `Global\TCAT.Dice.Mutex.<id>`. It fails with "device mutex already held" if another app owns the device.
3. Vendor IN req 0, 24 bytes: DCP global data with magic check.
4. Register for events (driver `+0x68`).
5. **DCP cmd 0/sub 0** (reset, seq := 0).
6. **cmd 0/sub 2**: system info, `*outLen=0x70`, stored at `this+0x28`. It throws "getting system info" if the reply is shorter than 0x70. Layout is UNKNOWN. INFERRED: strings `"serial number: "`, `"firmware version: "`, `"build date: "` at 0x009b3074..0x009b3160 have no recorded xrefs and are probably debug-dump labels for this block.
7. **cmd 0/sub 1** ×4: `supports_dcp_category(cat)` for cat = 1, 2, 3, 4. Payload is a u16 category (`&stack0x4`, len 2). Reply is a 1-byte bool, saved at `+0x98/+0x9e/+0xa8/+0xb8`.
8. If supported, in order:
   - cat 1 sub 0 → 4 bytes ("peaks caps", `+0x9a`)
   - cat 2 sub 0 → 8 bytes ("mixer caps", `+0xa0`)
   - cat 3 sub 0 → 12 bytes ("router caps", `+0xac`)
   - cat 4 sub 0 → 16 bytes ("nvm caps", `+0xbc`). `+0xbc` is the total NVM size and `+0xc0` the segment count.
9. For each NVM segment i: **cat 4 sub 1**, payload u32 i, reply 0x18 bytes. The segment table entry is `{u32 size, ...}`, kept at `+0xcc..+0xd4` as a vector of 24-byte entries. It throws "segments size exceed total nvm size" if the sum of sizes is larger than the total.

**App level. OBSERVED in `FUN_00724b30` (`MainContentComponent` action-message handler):**

10. A "device connected" style message carrying the USB PID (`ConnectedDeviceID`; 0x8fe0 = GoXLR, 0x8fe4 = GoXLR Mini, compared literally in the code).
11. Profile load (`FUN_00725980` reads `connectedProdID`; `FUN_0076b080` / `FUN_00636510` handle `lastLoadedProfile`).
12. Sets `sync+0x22 = 1` (the "device ready" gate tested at the top of `FUN_00683aa0`), sets `+0x1e2`, and calls **`FUN_00683aa0`**. That flushes every dirty flag set by the profile load (the constructor `FUN_00687c00` pre-sets `+0x20=0x1000101`, `+0x2b/+0x2d/+0x2e/+0x31/+0x32/+0x33`).

So the first wave after connect is the flush order of `FUN_00683aa0` (OBSERVED order):

| step | flag | sends |
|---|---|---|
| a | `+0x28` | 0x805 fader assigns |
| b | `+0x34` | 0x809 mute states |
| c | `+0x29` | 0x806 volumes |
| d | `+0x24` | 0x801 effect params |
| e | `+0x25` | 0x80b mic-param batch |
| f | `+0x27` | 0x802 scribbles |
| g | `+0x32` | 0x811 encoder modes, 4× defaults |
| h | `+0x2a` | 0x808 button states |
| i | `+0x2b` | 0x80b MIC_TYPE |
| j | `+0x2c/2d/2e` | 0x80b gain for the active mic type |
| k | `+0x33` | 0x814 fader display styles |
| l | `+0x36` | 0x811 pitch encoder mode |
| m | `+0x31` | 0x80a encoder positions |
| n | `+0x38` | 0x816 animation |
| o | `+0x23` | 0x803 colour map |
| p | `+0x26` | 0x804 routing (18 rows) |
| q | `+0xaf4` | 0x818 |
| r | `+0xaf5` | 0x817 |

13. Firmware/version queries: 0x80f sub 0 in `FUN_0077b610`, called from `FUN_0077d5d0` / `FUN_007270e0` (firmware-update check), and in the About page `FUN_006c9ba0`: 0x80f sub 1, then sub 0 three times.

---

## 3. Input from the device: buttons, faders, encoders, events

### 3a. Event-driven poll. OBSERVED in `FUN_00724b30`, `FUN_0067f6e0`, `FUN_0067fa00`.

There is no periodic timer for buttons. The device raises a notification (section 1), and the app turns it into the `"user:"` message.

`FUN_00724b30`, message "user:":
- Atomically takes and clears `bits = device+0x2c`.
- **bit 31 clear** → `FUN_0067f6e0(bits)` (sync object), which handles event bits:
  - `0x200000` → "swear" (`FUN_0067e170` + flush)
  - `0x400000`, `0x800000`, `0x1000000`, `0x2000000` → sampler handlers `FUN_00748f60` ("Playing"/"Stopped" sample state) / `FUN_00748c20` (delete sample tracks), selected by `sync+0x30`

  Then it issues **0x800** (args lost in decomp) and stores into `sync+0x3c`.
- **bit 31 set** → `*outLen = 0xC; FUN_00692d40(0x800,0,NULL,0,&reply,&outLen)`. The reply length must be exactly 12, else return.

**0x800 reply layout. OBSERVED from stack offsets in `FUN_00724b30`:**

| off | size | field | consumer |
|---|---|---|---|
| 0 | u32 | button bitmap (1 = pressed) | `FUN_0067fa00(buttons)` compares with previous `sync+0x3c` and dispatches press/release |
| 4 | u8[4] | encoder values, index 0..3 = pitch, gender, reverb, echo (index map OBSERVED in the `FUN_00687c00` table) | per changed byte i → `FUN_00681a40(i, value)` ("Encoder", REVERB_OUT_LEVEL, DELAY_OUT_LEVEL, GENDER_AMOUNT, PITCH_SHIFT, `_KNOB_POSITION`) |
| 8 | u8[4] | fader positions, fader 0..3 = A..D (`FaderMeter0..3`) | per changed byte i → `FUN_006825a0(i, value)`, which looks up `FaderMeter<i>.listIndex` and writes the level into `mixerTree`. Skipped once while `+0x1f8` is set (first poll after connect on PID 0x8fe4) |

The app keeps the last values at `MainContentComponent+0x124` (buttons), `+0x128` (encoders) and `+0x12c` (faders).

Encoder signedness: UNKNOWN. INFERRED to be a relative or absolute signed step count, because `FUN_00681a40` takes a `char`.

**Button bitmap. OBSERVED bit tests in `FUN_0067fa00`.** Names come from the strings each branch references (address-ordered). Release handlers are at lines 374-948 of that function.

| bit | mask | button | evidence |
|---|---|---|---|
| 0 | 0x000001 | effects1 (FX preset 1) | `&1` branch, "effects1" |
| 1 | 0x000002 | effects5 | `&2` branch, bank-count check `<5` |
| 2 | 0x000004 | sampleBankA | first test, "sampleBankA" |
| 3 | 0x000008 | sampleTopLeft | `(old^new)&8` → sampler `FUN_00748f60` |
| 4 | 0x000010 | mute1 (fader A mute) | release check + `FUN_007806d0` |
| 5 | 0x000020 | effects2 | `&0x20`, `<2` |
| 6 | 0x000040 | effects6 | `&0x40`, `<6` |
| 7 | 0x000080 | sampleBankB | `(char)param_2 < 0` |
| 8 | 0x000100 | sampleTopRight | sampler XOR test |
| 9 | 0x000200 | mute2 | release check |
| 10 | 0x000400 | effects3 | `&0x400`, `<3` |
| 11 | 0x000800 | robotEffect | `&0x800` (string order) |
| 12 | 0x001000 | sampleBankC | `&0x1000` |
| 13 | 0x002000 | sampleBottomRight | sampler XOR test (INFERRED which pad) |
| 14 | 0x004000 | mute3 | release check |
| 15 | 0x008000 | effects4 | `&0x8000`, `<4` |
| 16 | 0x010000 | hardtuneEffect | `&0x10000` |
| 17 | 0x020000 | sampleBottomLeft | sampler XOR test (INFERRED which pad) |
| 18 | 0x040000 | sampleClear | `&0x40000` |
| 19 | 0x080000 | mute4 | release check |
| 20 | 0x100000 | megaphoneEffect | `&0x100000` |
| 21 | 0x200000 | fxClear (FX on/off) | `&0x200000` → reads `fxClear` state |
| 22 | 0x400000 | swear (bleep) | release → "swear" |
| 23 | 0x800000 | muteChat (cough / mic mute) | `&0x800000`, release → `FUN_007806d0` |

The exact pad-to-bit assignment for bits 3/8/13/17 is INFERRED. The code only shows that those four bits go to the sampler-pad handler. Bits 11/16/20/21 are INFERRED from string order in the function (robotEffect, hardtuneEffect, megaphoneEffect, fxClear).

### 3b. Mic level meter. OBSERVED in `FUN_00677280` and `FUN_00687af0`.

- Request: `*outLen=2; FUN_00692d40(0x80c,0,NULL,0,&val,&outLen)`.
- The value is masked `& 0xFFFF` and written as an int property (Identifier `DAT_01f82790`) on a ValueTree. The UI meter reads it from there.
- Both functions are `Timer`-style callbacks: `param_1+4` / `*param_1` → sync object. They are gated on `sync+0x22`. The setting name `pollMeterLevel` is referenced in the sync ctor (`0x0068bdf3`).
- Timer period: UNKNOWN. Scale of the u16: UNKNOWN. INFERRED to be a linear peak level.
- No per-channel VU command was found. The DICE "peaks" category 1 (caps only at init) is the other candidate, but no app code issues cat 1 sub ≥1.

---

## 4. Per-command detail

### 0x801: set effect / DSP parameters (batch)

- **OBSERVED, `FUN_00686e20` and `FUN_00683aa0` (`+0x24`).** `FUN_00692d40(0x801, 0, list, count*8)`. `list` is the vector at `sync+0xf0` (count `+0xf8`) of 8-byte entries `{u32 paramId, u32 value}`.
- **OBSERVED, filler `FUN_00683880(paramId, value)`.**
  - It removes any existing entry with the same id, then appends one.
  - If `value < 0`: `value = (value + (int)(f(DAT_01ee1f68) + DAT_01ee1e40)) | 0xF0000000`, where f is `FUN_009053a0` (x87 math helper).
  - INFERRED: the constants make this a sign-extended 28-bit two's-complement encoding. In other words, negative values end up as ordinary 32-bit negatives with the top nibble set to F. The exact constants are UNKNOWN.
- Callers: `00678c60` (18 sites: ValueTree property changes), `0067e170`, `00681a40` (encoder turns), `004e1a30`, `00685140`, `00685280`, `006858c0`, `0068ca30`, `00687c00`.
- **paramId table. OBSERVED, `FUN_00687c00`, second name→int table** (strings paired with the int stored right after each `String` ctor):

| name | id | name | id | name | id |
|---|---|---|---|---|---|
| REVERB_OUT_LEVEL | 0x76 | DELAY_OUT_LEVEL | 0x75 | PITCH_SHIFT | 0x5d |
| REVERB_TYPE | 0x2e | DELAY_SOURCE | 0x1e | PITCH_SHIFT_THRESHOLD | 0x159 |
| REVERB_DECAY | 0x2f | DELAY_TEMPO | 0x1f | PITCH_SHIFT_INST_RATIO | 0x167 |
| REVERB_PREDELAY | 0x30 | DELAY_DIV_L | 0x20 | GENDER_AMOUNT | 0x60 |
| REVERB_DIFFUSE | 0x31 | DELAY_DIV_R | 0x21 | MEGAPHONE_STYLE | 0x3a |
| REVERB_LOCOLOR | 0x32 | DELAY_TIME_L | 0x22 | TRANS_DIST_AMT | 0x3c |
| REVERB_HICOLOR | 0x33 | DELAY_TIME_R | 0x23 | TRANS_HP | 0x3d |
| REVERB_HIFACTOR | 0x34 | DELAY_FB_L | 0x24 | TRANS_LP | 0x3e |
| REVERB_MODSPEED | 0x35 | DELAY_FB_R | 0x25 | TRANS_PREGAIN | 0x3f |
| REVERB_MODDEPTH | 0x36 | DELAY_XFB_L_R | 0x26 | TRANS_POSTGAIN | 0x40 |
| REVERB_EARLYLEVEL | 0x37 | DELAY_XFB_R_L | 0x27 | TRANS_DIST_TYPE | 0x41 |
| REVERB_TAILEVEL | 0x38 | DELAY_FB_CONTROL | 0x28 | TRANS_PRESENCE_GAIN | 0x42 |
| REVERB_DRYLEVEL | 0x39 | DELAY_FILTER_STYLE | 0x2a | TRANS_PRESENCE_FC | 0x43 |
| TRANS_PRESENCE_BW | 0x44 | TRANS_BEATBOX_ENABLE | 0x45 | TRANS_FILTER_CONTROL | 0x46 |
| TRANS_FILTER | 0x47 | TRANS_DRIVE_POT_GAIN_COMP_MID | 0x48 | TRANS_DRIVE_POT_GAIN_COMP_MAX | 0x49 |
| HARDTUNE_KEYSOURCE | 0x59 | HARDTUNE_AMOUNT | 0x5a | HARDTUNE_WINDOW | 0x5b |
| HARDTUNE_RATE | 0x5c | HARDTUNE_SCALE | 0x5e | HARDTUNE_PITCH_AMT | 0x5f |
| ROBOT_DRY_MIX | 0x14d | ROBOT_SYNTHOSC_PULSEWIDTH | 0x146 | ROBOT_SYNTHOSC_WAVEFORM | 0x147 |
| ROBOT_SYNTHOSC_PITCHBEND | 0x148 | ROBOT_SYNTHOSC_DETUNE | 0x149 | ROBOT_SYNTHOSC_GAIN | 0x14a |
| ROBOT_SYNTHOSC_LEADMIX | 0x153 | ROBOT_SYNTHOSC_CARRIERMIX | 0x154 | ROBOT_SYNTHOSC_RESOLUTION | 0x155 |
| ROBOT_SYNTHOSC_ESSLEVEL | 0x156 | ROBOT_VOCODER_LOW_FREQ | 0x133 | ROBOT_VOCODER_LOW_GAIN | 0x134 |
| ROBOT_VOCODER_LOW_BW | 0x135 | ROBOT_VOCODER_MID_FREQ | 0x139 | ROBOT_VOCODER_MID_GAIN | 0x13a |
| ROBOT_VOCODER_MID_BW | 0x13b | ROBOT_VOCODER_HIGH_FREQ | 0x136 | ROBOT_VOCODER_HIGH_GAIN | 0x137 |
| ROBOT_VOCODER_HIGH_BW | 0x138 | ROBOT_VOCODER_GATE_THRESHOLD | 0x157 | BLOCK_HARDTUNE | 0xd8 |
| BLOCK_DELAY | 0xd5 | BLOCK_REVERB | 0xd6 | BLOCK_MEGAPHONE | 0xd7 |
| BLOCK_ROBOT | 0x14e | BLOCK_GENDER | 0x150 | BLOCK_PITCH | 0x151 |
| MIC_INPUT_MUTE | 0x158 | MIC_BASS_GAIN | 0xf6 | MIC_BASS_F | 0xf5 |
| MIC_TREBLE_GAIN | 0x10d | MIC_TREBLE_F | 0x10c | MIC_COMP_SELECT | 0x14b |
| MIC_DYN_COMP_AMOUNT | 0x02 | MIC_COMP_THRESHOLD | 0x13d | MIC_COMP_RATIO | 0x13c |
| MIC_COMP_ATTACK | 0x13e | MIC_COMP_RELEASE | 0x13f | MIC_COMP_MAKEUPGAIN | 0x140 |
| MIC_GATE_AMOUNT | 0x14f | MIC_GATE_THRESOLD | 0x11 | MIC_GATE_MODE | 0x10 |
| MIC_GATE_ATTACK | 0x16 | MIC_GATE_RELEASE | 0x17 | MIC_GATE_ENABLE | 0x14 |
| MIC_GATE_ATTEN | 0x15 | MIC_DEESS_AMOUNT | 0x0b | BLEEP_LEVEL | 0x73 |
| MIC_SUBMIX_BOOL | 0x161 | | | | |

10-band mic EQ (full-size), as (F, GAIN, BW):

| band | F | GAIN | BW |
|---|---|---|---|
| 31.5 Hz | 0x126 | 0x127 | 0x128 |
| 63 Hz | 0xf8 | 0xf9 | 0xfa |
| 125 Hz | 0x113 | 0x114 | 0x115 |
| 250 Hz | 0x129 | 0x12a | 0x12b |
| 500 Hz | 0x116 | 0x117 | 0x118 |
| 1 kHz | 0x11d | 0x11e | 0x11f |
| 2 kHz | 0x12c | 0x12d | 0x12e |
| 4 kHz | 0x120 | 0x121 | 0x122 |
| 8 kHz | 0x109 | 0x10a | 0x10b |
| 16 kHz | 0x12f | 0x130 | 0x131 |

- The first table in the same constructor holds profile **defaults** (not ids). OBSERVED values:
  - EQ gains 0
  - EQ BW 0x10
  - EQ F codes 0x10, 0x28, 0x3f, 0x57, 0x6f, 0x87, 0x9f, 0xb7, 0xcf, 0xe7
  - mini-EQ BW 0xd, mini-EQ F 90/160/480/1500/4500/7800 (Hz, decimal)
  - MIC_GATE_THRESOLD −30, MIC_GATE_MODE 2, MIC_GATE_RELEASE 0x26, MIC_GATE_ENABLE 1, MIC_GATE_ATTEN −61, MIC_DEESS_AMOUNT 0x32, BLEEP_LEVEL −9

  INFERRED: the full-size EQ F values are frequency indices, not Hz.
- Value scaling per parameter: mostly the raw profile integer (`atoi` of the ValueTree property, OBSERVED in `00678c60`). Some are float properties scaled by `DAT_01ee2038` and offset by `DAT_01ee2448` before the call (OBSERVED at `00678c60` ~line 1294). The constants are UNKNOWN.
- The `0x20000/0x40000/0x1000` OR-ed into `local_308` in `00678c60` (~1602-1629) are local flags, not parameter-id bits (INFERRED).

### 0x80b: set mic parameters

- **OBSERVED, single-value form** (`006839a0`, `00685e80`, `00685f60`, `00686040`, `00686120`, `00683aa0` ×2). The payload is 8 bytes `{u32 key, u32 value}`, with `key = micParamMap[name] - 1` (`FUN_004e8b10` is `std::map<String,int>::operator[]`).
  - MIC_TYPE: value = `sync+0x40`, mapped `2→0`
  - MIC_GAIN_DYNAMIC: `+0x44`
  - MIC_GAIN_CONDENSER: `+0x48`
  - MIC_GAIN_TRS: `+0x4c`

  The gains are profile `atoi` values (OBSERVED `00687c00` tail).
- **OBSERVED, batch form `FUN_00686c40`.** The std::map at `sync+0xb20` (filled by `FUN_00683850(key, value)`, dirty `+0x25`) is serialised as N×`{u32 key, u32 value}` and sent in one 0x80b.
- **Key map. OBSERVED** in the `FUN_00687c00` third and fourth tables, stored as key+1 (they form one 37-entry array `local_19c`, size 0x25 OBSERVED). On-wire key = stored−1:

| name | key | name | key |
|---|---|---|---|
| MIC_TYPE | 0 | MIC_MINI_EQ_90HZ_F / GAIN / BW | 0x40000 / 0x40001 / 0x40002 |
| MIC_GAIN_DYNAMIC | 1 | MIC_MINI_EQ_250HZ_F / GAIN / BW | 0x40003 / 0x40004 / 0x40005 |
| MIC_GAIN_CONDENSER | 2 | MIC_MINI_EQ_500HZ_F / GAIN / BW | 0x40006 / 0x40007 / 0x40008 |
| MIC_GAIN_TRS (jack) | 3 | MIC_MINI_EQ_1KHZ_F / GAIN / BW | 0x50000 / 0x50001 / 0x50002 |
| CHAT_COMP_THRESHOLD/RATIO/ATTACK/RELEASE/MAKEUPGAIN | −1 (unmapped, stored 0) | MIC_MINI_EQ_3KHZ_F / GAIN / BW | 0x50003 / 0x50004 / 0x50005 |
| MIC_GATE_THRESOLD | 0x30200 | MIC_MINI_EQ_8KHZ_F / GAIN / BW | 0x50006 / 0x50007 / 0x50008 |
| MIC_GATE_ATTACK | 0x30400 | MIC_COMP_THRESHOLD | 0x60200 |
| MIC_GATE_RELEASE | 0x30600 | MIC_COMP_RATIO | 0x60300 |
| MIC_GATE_ATTEN | 0x30900 | MIC_COMP_ATTACK | 0x60400 |
| BLEEP_LEVEL | 0x70100 | MIC_COMP_RELEASE | 0x60600 |
| | | MIC_COMP_MAKEUPGAIN | 0x60700 |

- INFERRED: the batch path uses the same −1 convention, because the keys reach `FUN_00683850` after a map lookup (`FUN_004e8150`) in `00678c60`/`0067e170`. The "MINI" EQ keys apply to the Mini and to the full-size's 6-band "simple" EQ mode. The full-size 10-band EQ goes through 0x801 instead.
- Mic types: 0 = dynamic, 1 = condenser, 2 = jack/TRS. OBSERVED: the MIC_TYPE send maps 2→0, and the flush selects the gain flag by `+0x40` value 0/1/2 → DYNAMIC/CONDENSER/TRS.
- No reply.

### 0x802: scribble strip bitmap

- **OBSERVED, `FUN_006867a0`.** It walks the queue at `sync+0x108` (count `+0x110`) of 12-byte entries `{u8* data, u32 len, u16 index}` and sends `FUN_00692d40(0x802, index, data, len)`. On failure it shows "Failed to Change Scribble Strip".
- **OBSERVED, producer `FUN_00682940`.**
  - The index is `atoi(text after "scribble" in the PNG file name) − 1`, so 0..3 = faders A..D.
  - The image is a JUCE Image (canvas 0x9c×0x40 created first; a PNG is loaded into it).
  - Packing loop: for y in steps of 8 rows, for x from 14 to width−14: `byte |= 1<<bit` for bit 0..7 if `pixel(x, y+bit) != DAT_01f6b4a4` (background colour). Bytes are appended sequentially.
- INFERRED: with the 156-px canvas this gives 128 columns × 8 pages = **1024 bytes**, 1 bpp, page-major, LSB = top pixel of each 8-row page (SSD1306-style).
- No reply.

### 0x803: colour map

- **OBSERVED, `FUN_00686ff0` and `FUN_00683aa0` (`+0x23`).** `FUN_00692d40(0x803, 0, sync+0x514, 0x208)` = 130 × u32.
- **OBSERVED, filler `FUN_0067d7d0`.** `value = FUN_0057d920(hex) & 0xFFFFFF`. INFERRED: `getHexValue32` of the profile "RRGGBB" string, giving u32 `0x00RRGGBB` (bytes B, G, R, 0 on the wire). For colour1-type slots, "DIMMED"/"COLOUR2" off-styles can force 0.
- Layout below is in u32 index (byte offset = 4×index from `sync+0x514`). Element-to-name mapping is INFERRED from the string order in `FUN_0067d7d0` plus element counts and strides. Offsets are OBSERVED.

| u32 idx | element | per-element layout |
|---|---|---|
| 0..7 | scribble1..4 (idx×2) | only colour0 written |
| 8..11 | logoX | [8]=colour0, [9]=colour1, [10]=colour0, [11]=colour1 (written as identical pairs) |
| 12..19 | mute1..4 | 12+2i = colour0, 13+2i = colour1 (dimmable) |
| 20..75 | Fader A..D, 14 u32 each | 20+14i = colour0, 21+14i = colour1. The remaining 12 per fader are not written here (INFERRED: gradient/meter steps computed elsewhere or unused) |
| 76 | (gap) | |
| 77..88 | effects1..6 | 77+2i = colour0, 78+2i = colour1 |
| 89..100 | encoders pitch/gender/reverb/echo, 3 u32 each | +0, +1, +2. String order suggests colour1→+0, colour0→+1, colour2→+2 (INFERRED; the test order is unusual) |
| 101 | (gap) | |
| 102..107 | sampleBankA..C | colour0, colour1 |
| 108..117 | sampleClear, TopLeft, TopRight, BottomLeft, BottomRight (idx 0..4 from the table) | colour0, colour1 |
| 118..125 | megaphone, robot, hardtune, fxClear | colour0, colour1 |
| 126..129 | swear, muteChat | colour0, colour1 |

### 0x804: routing matrix row

- **OBSERVED, `FUN_00686ac0`.** For row r in 0..17: if `sync+0x14a+r*26` (13 u16 sent-copy) differs from `sync+0x31e+r*26` (13 u16 desired), or `+0xec` (force) is set, it sends `FUN_00692d40(0x804, r, row, 0x1a)`. On failure: "Failed to Change Routing".
- **Rows (input channel, L/R). OBSERVED, `FUN_0077f910`** (name → first row) and `FUN_00683080` (writes rows r and r+1):

| rows | input |
|---|---|
| 0/1 | none (never written by the routing UI; reserved) |
| 2/3 | mic |
| 4/5 | lineIn |
| 6/7 | console (the optical input; OBSERVED help text "Controls the level of the Optical input / CONSOLE" in `FUN_00776150`) |
| 8/9 | system |
| 10/11 | game |
| 12/13 | chat |
| 14/15 | music |
| 16/17 | sample |

- **Columns (output, u16 index). OBSERVED in `FUN_0077f7a0`:** "Stream"=2, "LineOut"=8, "Sampler"=6, plus two short (unlisted) strings → 4 and 0. `FUN_00683080` writes L-row to the even column and R-row to the odd column.

| cols | output |
|---|---|
| 0/1 | headphones. INFERRED: the attribute is "…ToHP", confirmed by the `findings/samples` profiles (`micToHP` etc.) and the "Mute to Phones" string |
| 2/3 | stream (broadcast) |
| 4/5 | chat (voice chat mic) |
| 6/7 | sampler |
| 8/9 | line out |
| 10/11 | unused by the app |
| 12 | hardtune pitch-detect source (mono) |

  Column 12 evidence (OBSERVED, `FUN_00682eb0`, HARDTUNE source): "ALL" (3-char string) writes 0x400 into rows 4, 5, 8..11, 14, 15 col 12. MUSIC / GAME / LINEIN / SYSTEM write 0x1000 into the corresponding row pair, col 12, and 0 elsewhere.
- **Cell value:**
  - The routing UI writes `atoi(profile value)`. Sample profiles use 8192 = 0x2000 for on and 0 for off.
  - Mute logic (`FUN_0077f2d0`) uses 0x2000 masks.
  - Ctor defaults (OBSERVED `FUN_00687c00`) are all 0 except mic→sampler (row 2 col 6, row 3 col 7) = 0x1000. The sent-copy is preset to 1 so that every row is sent on first flush.
  - INFERRED: the u16 is a linear gain where 0x2000 = unity, 0x1000 = −6 dB and 0x400 = −18 dB.
- No reply.

### 0x805: fader channel assignment

- **OBSERVED, `FUN_006865a0`.** Vector at `sync+0xfc` (count `+0x104`) of `{u32 value, u8 dirty}`. For each fader i (0..3) whose dirty byte is set, it sends `FUN_00692d40(0x805, i, &value, 4)` and clears dirty. On failure: "Failed to Change Fader Association".
- **OBSERVED, filler `FUN_0067f260`.** `value = FUN_0077fed0(FUN_0077fe50(channel))`. That is the identity for 0..8 and for 10, and 0xb otherwise. The value is a u32 channel id from the channel table (section 5).
- No reply.

### 0x806: channel volume

- **OBSERVED, `FUN_006863c0`.** For map index m in {0, 1} (std::maps at `sync+0xb10` and `+0xb18`) and each `(key, value)`, it sends `FUN_00692d40(0x806, (m<<4 | key) & 0xff, &valueByte, 1)`. On failure: "Failed to Change Fader Position".
- **OBSERVED, `FUN_00773260`, `FUN_00773470`, `FUN_00775d00`** (per-channel mixer objects; the `0064f970` caller references micLevel…consoleLevel):
  - `sub = channel(+0x30) | (mixB ? 0x10 : 0)`.
  - `payload = (u8)(int)(level_float * DAT_01ee1f78)`. INFERRED: `DAT_01ee1f78` = 255.0, because profiles store levels 0..255 (sample `mixerTree micLevel=0..255`).
- Sub bit 4 = mix B (submix). INFERRED from `submixerTree`/`SubmixSliders` RTTI and the second slider-set objects (`+0x14` vs `+0x18`).
- No reply.

### 0x808: button LED states

- **OBSERVED, `FUN_00686200` and `FUN_00683aa0` (`+0x2a`).** 24 bytes at `sync+0x4f2`. Byte index = button index (map name→u8 built in the `FUN_00687c00` 24-entry array from mute1-4, effects1-6, sampleBankA-C, sampleClear, sampleTopLeft, sampleTopRight, sampleBottomLeft, sampleBottomRight, megaphoneEffect, robotEffect, hardtuneEffect, fxClear, swear, muteChat).
- The index values were passed by pointer and lost in the decompilation. INFERRED: they equal the 0x800 button-bitmap bit numbers (24 names = 24 bits).
- **State codes. OBSERVED in `FUN_0067e170` and `FUN_0067dfd0`:**

| code | meaning |
|---|---|
| 1 | on |
| 2 | off with default off-style |
| 3 | blinking (on + "blink" property) |
| offStyle-mapped | `FUN_004e8580` map from "DIMMED"/"COLOUR2"/"DIMMEDCOLOUR2"; values UNKNOWN |

  Sample pads: Playing = 1, Stopped = 2, Recording = 3, other/empty = 4.

### 0x809: channel mute state

- **OBSERVED, `FUN_00685ca0` and `FUN_00683aa0` (`+0x34`).** Vector at `sync+0x120` (count `+0x128`) of 8-byte `{u32 key, u8 state}`. Sends `FUN_00692d40(0x809, key, &stateByte, 1)`, where the byte is `(state != 0)` (via `__aullshr` of the 64-bit element).
- **OBSERVED, fillers `FUN_0067f0e0` / `FUN_00684820`.**
  - Key = the channel assigned to fader `param_2` (`*(sync+0x760+i*8)+0x78`), or `sync+0xad4` for index 5.
  - State = `FUN_00780270(FUN_0077fe50(ch))`, which evaluates mute and mute-target settings.
- INFERRED: 1 = muted. Mute-to-specific-output ("Mute to Stream/Voice Chat/Phones/Line Out", `FUN_006848a0`) is done by rewriting routing (0x804) in `FUN_0077f2d0`, not by this command.

### 0x80a: encoder LED position

- **OBSERVED, `FUN_006862d0` / `FUN_00683aa0` (`+0x31`).** For i in 0..3, if the dirty flag `sync+0x50b+2i` is set, it sends `FUN_00692d40(0x80a, i, sync+0x50a+2i, 1)`. On failure: "Failed to Change Encoder Position".
- Index = 0 pitch, 1 gender, 2 reverb, 3 echo.
- The value is a signed char computed in `00678c60` / `00687c00` from the effect amount. Pitch with hardtune on uses `value/12`, OBSERVED at `00678c60` ~line 902.
- No reply.

### 0x811: encoder ring mode

- **OBSERVED, `FUN_00685e00` / `FUN_00683aa0` (`+0x32`), defaults.** For i in 0..3: payload `{b0, b1}` with `b0 = byte i of 0x00000101 = [1,1,0,0]` and `b1 = byte i of 0x02020404 = [4,4,2,2]`. So:

| encoder | payload |
|---|---|
| pitch | [1, 4] |
| gender | [1, 4] |
| reverb | [0, 2] |
| echo | [0, 2] |

- **OBSERVED, `FUN_00685c30` / `+0x36`, pitch only.** Sub 0: `b0 = hardtuneOn(+0x35) ? 3 : 1` and `b1 = hardtuneOn ? (+0x37 ? 1 : 2) : 4`.
  - `+0x37` = (range == `DAT_01ee2008`), OBSERVED `00678c60` ~906/1537.
- INFERRED meanings:
  - b0 = ring mode: 0 = fill from left, 1 = centred/bipolar, 3 = hardtune/stepped.
  - b1 = resolution or step size.

### 0x814: fader display style

- **OBSERVED, `FUN_00685d90` / `FUN_00683aa0` (`+0x33`).** For fader i in 0..3 with dirty `sync+0x71e+3i`, it sends `FUN_00692d40(0x814, i, sync+0x71c+3i, 2)`.
- The two bytes come from a style→u16 map lookup (`FUN_004e8850`), written at `00687c00` ~1553-1559 and `00678c60` ~1884-1888. The map is built from the strings TWO COLOR / GRADIENT / METER / GRADIENT_METER (`FUN_004e8ed0` ×4 in the ctor).
- Code values: UNKNOWN (passed by pointer, lost). INFERRED: byte0 = style, byte1 = flags (meter on/off).
- (`FUN_00685d90` decompiles with `&local_8` uninitialised. That is a decompiler artefact; the `FUN_00683aa0` copy shows the source.)

### 0x816: animation

- **OBSERVED, `FUN_00686f20` / `FUN_00683aa0` (`+0x38`).** 5 bytes at `sync+0x730`. Error string "Failed to send Animation DCP command".
- **OBSERVED, filler `00678c60` (~1215-1280):**

| byte | value |
|---|---|
| [0] | enabled = 1, except 0 when mode == 5 |
| [1] | mode = `atoi(animationMode)`. On PID 0x8fe4 (Mini), 4 → 5 and enabled → 0 |
| [2] | Identifier `DAT_01f82798` |
| [3] | `DAT_01f828f8` |
| [4] | `DAT_01f82914` |

  Mode 3 or 5 also sets the colour-dirty flag.
- INFERRED, from the Lighting UI `FUN_00707c60` (list order "Rainbow Retro, Rainbow Bright, Rainbow Dark, Simple, Ripple"; labels "GRADIENT MOD 1/2", "WATERFALL SETTINGS", up/down arrows):
  - mode: 0 RainbowRetro, 1 RainbowBright, 2 RainbowDark, 3 Simple, 4 Ripple, 5 None
  - [2] = mod1, [3] = mod2, [4] = waterfall direction

### 0x817 / 0x818: submix routing / monitored mix (INFERRED meaning)

- **OBSERVED.**
  - 0x817: `FUN_00685b60` / `FUN_00683aa0` (`+0xaf5`) send 8 bytes = `*(u64*)(sync+0xb00)`.
  - 0x818: `FUN_00685bd0` / `FUN_00683aa0` (`+0xaf4`) send 1 byte = `**(u8**)(sync+0xaf8)`.
  - No writers were found by direct offset; they are set through pointers.
- INFERRED. These are the newest command ids and only appear next to submix code. The sample profiles contain `mixRoutingTree headphoneMix`, `submixerTree/monitorTree monitoredOutput/headphoneMix` and `submixMode`, and the RTTI has `MixAssignment` and `_Ref_count_obj2<MixId>`. The likely reading is:
  - 0x818 = which mix (A/B) is monitored on headphones (MixId byte).
  - 0x817 = per-output mix-A/B assignment bitmask (u64).

  Confidence is low to medium.

### 0x80f: hardware / version info

- **OBSERVED, sub 0, reply 0x18 bytes:**
  - `FUN_00727360`: `w0 = u32@0` gives `major=(w0>>12)&0xf`, `minor=(w0>>8)&0xf`, `patch=w0&0xff`, and `build = u32@4`.
  - `FUN_007272b0`: `w = u32@0x14` gives `(w>>20)&0xf`, `(w>>12)&0xff`, `w&0xfff`, and `build = u32@0x10`.
  - `FUN_00727230`: `u32@0xc`.
  - `FUN_00724aa0` and `FUN_0077b610`: `u32@0` and `u32@4` (firmware version and build, used for update compatibility via `FUN_00505860`).
- **OBSERVED, sub 1, `FUN_007271a0`.** Reply up to 0x30 bytes, turned into a `juce::String`.
- INFERRED. The About page `FUN_006c9ba0` calls sub1, `00727360`, `007272b0`, `00727230` in that order. The About layout `FUN_006ed3a0` creates `serialNumber`, `firmwareNumber`, `diceNumber`, `fpgaNumber` in the same order, each falling back to "Not Connected". So:
  - sub1 = serial number
  - @0/@4 = firmware version.build
  - @0x10/@0x14 = DICE firmware version
  - @0xc = FPGA version/number
  - @8 = UNKNOWN

### 0x810: firmware update control

All OBSERVED in `FUN_0077bfb0` through `FUN_00727410`. The arguments were rebuilt from the decompiler's stack stores `local_fc`=cmd, `ppppiStack_f8`=sub, `local_f4`=data, `local_f0`=len, `local_ec`=out, and outLen → `local_80`=4. Strings: "Firmware Update", "Device is Verifying Update", "Installing Update On Device".

1. `0x810/0` → u32 status must be 0 (enter update / prepare).
2. `FUN_006929a0` uploads the image through the firmware-management thread `FUN_00693860`:
   - NVM erase: cat 4 sub 2, then poll sub 3
   - write: cat 4 sub 4 chunks of `maxTransfer−12` bytes
   - CRC verify: cat 4 sub 6, compared with a local CRC32 (table at `009b3430`). On success: "nvm fw crc success".
3. On failure → `0x810/2` (abort).
4. `0x810/1` → status 0, then a `DCPPollTask` dialog "Device is Verifying Update".
5. `0x810/3` → status 0, then a `DCPPollTask` "Installing Update On Device".
6. `0x810/4` → finish (INFERRED: commit/reboot).
7. Any failure → `0x810/2`.

**`DCPPollTask` (RTTI `.?AVDCPPollTask@@`).** OBSERVED: ctor `FUN_00505f20` is a `juce::ThreadWithProgressWindow` with title, progress bar, cancel button, 10 s timeout. `run()` is `FUN_00506050`:
- `0x810/5`, outLen 0x18.
- `progress = (double)u32@0x14 / u32@0x10`.
- Loop until `u32@8` ∈ {2, 3} (done/failed, INFERRED) or the thread is cancelled (`+0x40`).
- If total is 0 it sets `+0xac` = error.

### NVM details (cat 4)

All OBSERVED.

- **sub 2** (`FUN_0061f2f0`): payload `{u32 seg, u32 0}`.
- **sub 3** progress poll: payload `{u32 seg, u32 n}`, reply 1 byte. It loops `(eraseTimePerBlock * ceil(segSize/64K) * 2)/100` times with Sleep(100) until the reply is 0xFF. `eraseTime` is `u16@nvmCaps+0xa` (`this+0xc6`).
- **sub 4** (`FUN_0061ee90`): buffer `[u32 seg][u32 offset][u32 0][data]`. Chunk = `vtable+4()` (max DCP payload) − 12. The offset is advanced after each chunk.
- **sub 6** (`FUN_0061f100`): request `{u32 seg, u32 offset, u32 runningCrc, u32 remainingLen}`, reply `{u32 crc, u32 processedLen}`. It repeats until the remaining length is 0. It errors with "bad sizes returned from device doing nvm_crc32".

---

## 5. Enumerations

### Channel id (volume, mute, fader assign)

OBSERVED: `FUN_00687c00` level table (`*Level` name → int, 12-entry array `local_74`).

| id | name | notes |
|---|---|---|
| 0 | mic | |
| 1 | lineIn | |
| 2 | console | optical |
| 3 | system | |
| 4 | game | |
| 5 | chat | |
| 6 | sample | |
| 7 | music | |
| 8 | headphone | |
| 9 | mic2headphoneSub | mic monitor |
| 10 | lineOut | |
| 11 | bleep | |

Helpers (OBSERVED): `FUN_0077fe50` maps 0..8→same, 10→9, others→10. `FUN_0077fed0` maps 0..8→same, 9→10, others→11. They convert between the app-internal order (which swaps 9/10) and this table.

### Per-category indices

OBSERVED in the `FUN_00687c00` 36-entry table:

| category | indices |
|---|---|
| scribble | 1..4 → 0..3 |
| mute | 1..4 → 0..3 |
| FaderMeter | 0..3 → 0..3 |
| effects | 1..6 → 0..5 |
| encoders | pitch 0, gender 1, reverb 2, echo 3 |
| sample banks | A 0, B 1, C 2 |
| sample pads | sampleClear 0, TopLeft 1, TopRight 2, BottomLeft 3, BottomRight 4 |
| effect buttons | megaphone 0, robot 1, hardtune 2, fxClear 3 |
| other | swear 0, muteChat 1 |

### Notification word bits (interrupt)

OBSERVED in `FUN_006212b0`, `FUN_0067f6e0`, `FUN_00724b30`:

| bit(s) | meaning |
|---|---|
| bit 0 of payload byte 2 | DCP response ready |
| bit 21 | swear |
| bits 22..25 | sampler events |
| bit 31 | input state changed → poll 0x800 |

Bits 22..25 meaning is INFERRED: per-pad sample playback finished.

---

## 6. Unknowns / open items

1. **Constants.** Constants not resolved from the decompilation include:
   - `DAT_01ee1f78` (volume scale, assumed 255.0)
   - `DAT_01ee1f68`/`DAT_01ee1e40` (negative-value encoding in 0x801)
   - `DAT_01ee2038`/`DAT_01ee2448` (float-param scaling)
   - `DAT_01f6b4a4` (scribble background colour)

   Reading them needs the PE `.rdata` bytes.
2. **Lost by-pointer constants.** Values passed by pointer were lost: button index per name (0x808), the fader-style codes (0x814), and the offStyle→state map (0x808 codes for DIMMED/COLOUR2/DIMMEDCOLOUR2).
3. **0x817 / 0x818 semantics** (submix routing / monitor mix): only payload sizes and sources are observed.
4. **0x800 reply.** Encoder value signedness is unknown, and so is whether the faders are 0..255 raw. The non-bit31 branch's use of the 0x800 reply in `FUN_0067f6e0` is unclear because the decompilation lost the output arguments.
5. **0x80c.** The u16 scale and the polling period of the mic meter timer are unknown.
6. **cmd 0 sub 2 system info.** The 0x70-byte layout is unknown, as are the cat 1/2/3 capability contents and NVM caps fields other than `+0` (total size), `+4` (segment count) and `+0xa` (erase time).
7. **0x80f sub 0.** The field at offset 8 is unknown.
8. **Encoder colour slot order** (0x803 idx 89..100) and the scribble/logoX second-slot semantics are INFERRED from branch order only.
9. **Firmware-update sub 4 and the `DCPPollTask` terminal statuses** (2 = success? 3 = failure?) need confirmation.
10. **Exact bit numbers for the four sampler pads and four FX buttons** in the 0x800 bitmap are INFERRED from string order. Mutes, banks, effects1-6, swear and cough are OBSERVED.
