# GoXLR App v1.6.4.014: behaviour that lives in the PC app

Scope: logic the replacement app has to reproduce itself. This does not cover raw USB payloads or the profile XML encoding (other agents own those).
Sources: `dump/decomp_all.c` (Ghidra decompile), `dump/strings_xrefs.txt`, my own Ghidra disassembly passes on a *copy* of the project (scratch). The disassembly recovered string and immediate arguments the decompiler dropped. Also the user files and the Stream Deck plugin, extracted to `findings/streamdeck/`.
Tags: **OBSERVED** means seen in code or files, with the address or path given. **INFERRED** means reasoned from the evidence. **UNKNOWN** means not resolved.

Function names used below are my own labels. Ghidra calls them FUN_xxxxxxxx.

| addr | role |
|---|---|
| 00692d40 | `sendDeviceCommand(cmd, idx, data, len, outBuf, outLen)` |
| 00724b30 | MainContentComponent `actionListenerCallback`. Message dispatch: `"user:"`, `"Connected:"`, `"Disconnected:"` |
| 0067fa00 | button-mask change handler. This is the core of the button state machines |
| 0067f6e0 | fast "user event" handler (pad press, bleep press) |
| 00683aa0 | dirty-flag flush that pushes queued state to the device |
| 00748f60 | sampler pad handler `(pad, phase)` |
| 00748c20 | sampler pad clear |
| 007806d0 / 00780900 / 00781010 | VirtualMixer mute release / press / hold-timer callback |
| 00780f30..00781010 | VirtualMute vtable |
| 0067e170 | generic `setButtonLed(name, on)` |
| 00825e40 / 008265f0 | `juce::Timer::startTimer(ms)` / `stopTimer()` |

---

## 1. Hardware buttons

### 1.1 Input path
* **OBSERVED** (00724b30). The device layer posts a JUCE action message.
  * If the message starts with `user:`, the app reads a pending event word from the device object at +0x2c (under a critical section) and clears it to 0.
  * If the word is non-negative, it goes to the **fast path** 0067f6e0(word).
  * If the word is negative, the app sends cmd **0x800** (GetButtonStates) and expects 12 bytes back:
    * bytes 0..3 are the button bitmask, passed to 0067fa00(mask);
    * bytes 4..7 are compared per byte with the cache at +0x128, and any change calls 00681a40, the **encoder** handler (reverb/echo/pitch/gender knob → DSP params plus `*_KNOB_POSITION`);
    * bytes 8..11 are compared per byte with the cache at +0x12c, and any change calls 006825a0, which uses `FaderMeter`/`listIndex`/`mixerTree` (fader-related).
* **OBSERVED** (0067f6e0). Fast-path bits:
  * 0x400000, 0x800000, 0x1000000, 0x2000000 are **pad press** for TL, TR, BL, BR. Each calls `748f60(pad, 0)`, or `748c20(pad)` when Clear mode is armed.
  * 0x200000 is **bleep press**, which calls `67e170("swear", on)` and then flushes.
  * Afterwards the handler re-reads 0x800, stores the result as the "previous mask" at +0x3c, and clears the Clear-mode flag (+0x30).
  * **INFERRED**: press events for pads and bleep come from the device's interrupt event, which keeps them low latency. Releases are found by the mask diff.
* **INFERRED**: there is no periodic button poll. Polling is event-driven by `user:` notifications. I found no timer that issues 0x800.

### 1.2 Button bitmask (bit → button), OBSERVED in 0067fa00 by name and by handler
| bit | mask | button | bit | mask | button |
|---|---|---|---|---|---|
|0|0x1|effects1 (FX preset 1)|12|0x1000|sampleBankC|
|1|0x2|effects5|13|0x2000|pad BottomRight (idx 3)|
|2|0x4|sampleBankA|14|0x4000|Fader3 mute|
|3|0x8|pad TopLeft (idx 0)|15|0x8000|effects4|
|4|0x10|Fader1 mute|16|0x10000|hardtuneEffect|
|5|0x20|effects2|17|0x20000|pad BottomLeft (idx 2)|
|6|0x40|effects6|18|0x40000|sampleClear|
|7|0x80|sampleBankB|19|0x80000|Fader4 mute|
|8|0x100|pad TopRight (idx 1)|20|0x100000|megaphoneEffect|
|9|0x200|Fader2 mute|21|0x200000|fxClear (the "FX" button)|
|10|0x400|effects3|22|0x400000|swear (bleep)|
|11|0x800|robotEffect|23|0x800000|cough (mic mute)|

The bit order matches goxlr-utility's `Buttons` enum (**INFERRED** cross-check).

### 1.3 Press dispatch (0067fa00, OBSERVED)
The function returns early if the mask equals the previous mask. The press logic is an **else-if chain on the current mask**: only the first matching bit acts, in this order:
1. bankA, bankB, bankC
2. effects1, effects2, effects3, effects4, effects5, effects6
3. mute1, mute2, mute3, mute4
4. fxClear, hardtune, megaphone, robot
5. sampleClear, cough

After the chain, the release logic runs on bits that are set in the old mask and clear in the new one.

| Button | Press | Release |
|---|---|---|
| Sample bank A/B/C | calls the bank listener (`[+8]->vfn+8("sampleBankX")`). This sets `selectedSampleStack` and recolours the pads (INFERRED) | – |
| FX preset 1–6 | Reads the bank `state`. If the bank is not already selected, starts the per-button LambdaRepeatingTimer at **1500 ms** (PUSH 0x5dc ×7) | If the hold already fired (flag +0x13c+i), the flag is cleared and nothing else happens. If save mode is armed (+0x142), calls 00677530, which copies the live `effects` into that `preset` (save), then clears `blink`. Otherwise sets `blink`=0, `selectedEffectBank`=effectsN, `selectedContext`, and loads the preset with 0067d1e0. The timer is stopped in every case |
| FX preset **hold fires** (00687640) | Sets held flag +0x13c+i, sets `blink` on that bank, stores the previous `state` (+0x148) and bank name (+0x144), and arms save mode +0x142. **INFERRED** UX: the button blinks; a following release or press of the same preset saves into it, while another button cancels | |
| fxClear / Hardtune / Megaphone / Robot | Toggles the node's `state` property (atoi(state)==1 ⇒ 0, else 1). A ValueTree listener then pushes DSP and LED changes | – |
| Fader mute 1–4 | 00780900(n): see §1.4 | 007806d0(n), unless the "release already consumed by hold" flag (VirtualMixer+0x384, i.e. +0xae4) is set; that flag is cleared |
| Cough | 00780900(5) using the cough VirtualMute (VirtualMixer+0x338) | 007806d0(5) |
| sampleClear | toggles Clear mode (+0x30) and writes `sampleClear.state`. The next pad press clears that pad (00748c20 sets `volatileTree.deleteSampleTracksButtonName/BankName` for the UI to delete). Clear mode resets after one pad press | – |
| Bleep (swear) | via the fast path, `67e170("swear", 1)` | `67e170("swear", 0)` when bit 22 falls |
| Pads | via the fast path, `748f60(pad, 0)` | on any change of the pad bit in the mask diff, `748f60(pad, 1)` (see §2.4) |

### 1.4 Mute state machine (VirtualMute, OBSERVED 00781190, 00780900, 007806d0, 00780f30..00781010)
* Each channel has a VirtualMute with these fields:
  * `state` at +0x30: **0 = unmuted, 1 = muted (to the configured Mute Function), 2 = muted to ALL**;
  * `holdMs` at +0x2c, default **0x5dc = 1500 ms**;
  * `toggleMode` at +0x38, default 1;
  * `heldFlag` at +0x18.
* `setState(s)` (vfn+0x10): `s==0` writes the "unmuted" value to the output; `s==1 or 2` writes the "muted" value.
* **Toggle mode** (fader mutes, and cough with `coughButtonToggleSetting`=Toggle):
  * press starts a 1500 ms timer, unless already in state 2 (then nothing on press);
  * **release before 1500 ms** stops the timer and calls `tapRelease`: 0→1, 1→0, 2→0;
  * **timer fires** (00781010) stops the timer, sets heldFlag, and immediately runs the release handler with `holdRelease`: 0 or 1 → **2 (Mute All)**, 2→0. It also sets "suppress next physical release" (+0x384);
  * so a long hold acts at 1.5 s while the button is still down, and the later release is ignored.
* **Hold mode** (cough with the "mutes only while held" setting, toggleMode=0): press calls setState(1) and applies; release calls setState(0). The mute is momentary.
* Mute Function enum (006848a0, OBSERVED): **0 Mute All, 1 Mute to Stream, 2 Mute to Voice Chat, 3 Mute to Phones, 4 Mute to Line Out**. Profile keys: `mute1Function..mute4Function`, `coughButtonMuteSourceSelection`, `coughButtonToggleSetting`, `coughButtonIsOn`, `muteN`/`muteNstate`.
* The release handler (007806d0) then does product-specific volume save/restore, keyed on the state transition:
  * fields +0x28..+0x2b hold the saved fader values; +0x0c is "muted";
  * 0x8fe0 = full-size gets special handling;
  * `[+0x380]` is a listener: `vfn+0x10(muteFunction, 0/1)` applies the routing change, and `vfn+8(n)` notifies the UI/LED.
  * Channel 5 (cough) interacts with the "chat mic" path through 0077fbf0 when the mic channel is involved.
  * **INFERRED**: muting "to X" is done by changing routing or submix outputs from the app, not by a device-side mute mode.
* For the UI, the app posts (muted bool, mute-function name, isMuteAll).

### 1.5 LEDs (button states), OBSERVED
* The app keeps a **24-byte per-button state array** at ControlValueChangeListener+0x4f2. It is sent as **cmd 0x808** (len 0x18) in the dirty flush (00683aa0, flag +0x2a), and also directly from 00686200.
* Values written:
  * `67e170`: on gives **1**, or **3** if the node has `blink`=1 or is the special-cased name; off gives **2**, or the per-button "inactive style" table value.
  * Sampler (0067dfd0): **Playing=1, Stopped(loaded)=2, Recording=3, Empty=4**.
* **INFERRED** meaning (consistent with goxlr-utility): 1 = On (colour 1), 2 = Dimmed colour 1, 3 = Flashing, 4 = Colour 2 (inactive colour). The off style ("Dim", "Inactive colour", "Dimmed inactive colour") comes from the profile.
* **Blinking is done by the device** (state 3); the app runs no blink timer.
* The array index is name→index via a map (004e8930). **INFERRED**: the index equals the bit number in §1.2.
* Other queued flushes in 00683aa0:
  * 0x801 effect params (len n×8)
  * 0x803 colour map (0x208 bytes)
  * 0x809 per-channel state (1 byte each)
  * 0x80a encoder positions (4 encoders)
  * 0x80b mic gain/type (8 bytes)
  * 0x811 (4 × 2 bytes; also `{1|3, 1|2|4}` for the cough/bleep pair)
  * 0x814 (4 × 2 bytes)
  * 0x816 animation (5 bytes)
  * 0x817 (8 bytes)
  * 0x818 (1 byte)
  * plus 0x802/0x804/0x805/0x806 from helper functions

  Every send is gated on `MainContentComponent+0x184` (device open).

---

## 2. Sampler

### 2.1 Audio devices (PlaybackEngine 007446f0, OBSERVED)
* Uses a JUCE AudioDeviceManager with device type **"Windows Audio"** (WASAPI shared).
* It picks the **output** and the **input** whose names contain **"Sample"**, or the legacy **"Reserved"**, and also **"GoXLR"**. That is the GoXLR "Sample" playback endpoint and the "Sample" capture endpoint (the Sampler mix), with fallback name "Reserved".
* Until the engine opens, pad presses show "Playback Engine is Not Ready / Please wait a few seconds while the playback engine initializes" (00744e10).

### 2.2 Recording (00748f60 phase 0 on an empty pad; 004faf20; 004fb2a0)
* Triggered when a pad is pressed with **no tracks** and recorder state 0.
* The path is `samplesPath\Recorded\` (004f56f0 creates "Recorded").
* The file name is `"Recording_" + Time::formatted("%Y-%m-%dT%I%M%S") + ".wav"`. **OBSERVED quirk: `%I` is the 12-hour clock with no AM/PM**, so names collide between AM and PM.
* Writer: JUCE WavAudioFormat through ThreadedWriter, FIFO 0x8000 samples, on the "Audio Recorder Thread" TimeSliceThread (2000 ms stop timeout).
* Recorded files are **48 000 Hz, 2 ch, 24-bit PCM**, with a JUCE `JUNK` chunk (OBSERVED in the user's recordings).
* Pad LED goes to Recording (3) and the `state` property to "Recording".
* **Stop** happens on **pad release** (phase 1, pad empty, state 3). That makes it **record-while-held**.
  * If the file is shorter than 0x69 bytes (`File::getSize()<105`), the pad is set to **Empty** and nothing is kept.
  * Otherwise the pad goes to Stopped and `recordNotificationTree{buttonName, bankName, filename}` is posted along with `browserUpdate/updateBrowser`, so the UI assigns the file to the pad and refreshes the browser.
  * On error: "Error in Recording a Sample" and the pad goes back to Empty or Stopped.

### 2.3 Track model and positions
* Each pad × bank (3 banks: `sampleStackA/B/C`, current bank at +0x228) holds a track list:
  * `track_N` with `StartPosition`, `EndPosition`, `StartFadePosition`, `EndFadePosition`, `NormalizedGain`;
  * per pad: `playbackMode`, `playOrder` (Sequential or Random; `playOrderList`).
* Positions are stored as **percent of track length** (0–100). The constant is 100.0f at 01ee239c (00631220 sets end; 00631280 sets start, with start-fade = start + 0.004 %; 006311b0 sets end-fade, clamped to ≤ end).
* 00630fa0 = start playback; 00631070 = stop playback.

### 2.4 Playback modes (enum from the UI 00645630; behaviour from 00748f60)
| value | name | press (phase 0) | release (phase 1) |
|---|---|---|---|
|0|Play-Next|stop if playing, then play the next track per playOrder|–|
|1|Play-Stop|if playing, stop (pad goes to "Stopped"); else play next|–|
|2|Play-Fade|if playing, **fade out**; else play next|–|
|3|Stop On Release|play next|if playing, stop|
|4|Fade On Release|play next|if playing, fade out|
|5|(not in the UI list; handled like Play-Stop)|same as 1|–|

* **Fade out** sets the end-fade at the current position. If more than **3.0 s** remain (01ee1f88), the end moves forward (INFERRED: to current + 3 s). The pad state becomes 2 (fading).
* On play, the pad LED becomes Playing (1). The next-track index is advanced by 00744d60 and stored by 00745fa0.

### 2.5 Loudness normalisation (TCLoudnessProc.dll, OBSERVED 004fa6b0/004fa8f0)
* When a file is added to a pad (00745850 creates AnalyzeTask "Analyzing Track"), the app does the following:
  * it decodes the file, resamples to **48 kHz stereo**, and runs a **two-pass** analysis through `CreateTCLoudnessProc` with vtable methods init(sampleRate, target), beginPass(n), process(buf, 48000), endPass(n), getResult;
  * the target at AnalyzeTask+0xb0 is **-23.0** (0xc1b80000), i.e. **EBU R128, -23 LUFS**;
  * the gain is `10^(x/20)` (pow with 10.0), stored as float `NormalizedGain`;
  * progress runs 5→50 % in pass 1 and 50→95 % in pass 2.
* `sampleTable.json` (%APPDATA%\TC-Helicon\GoXLR) maps filename → {path, gain}. The user's recordings all show `gain: -1.0`. **INFERRED**: -1 means not analysed, or the default.
* The replacement can use any EBU R128 meter with a -23 LUFS target.

---

## 3. Hotkeys, Windows integration, network

### 3.1 keyBinds.xml (OBSERVED 006cd610, 004f6ce0, JUCE KeyPressMappingSet)
* Path: `%APPDATA%\TC-Helicon\GoXLR\keyBinds.xml`. It is written through `keybindstemp.xml` and then renamed, UTF-8.
* Format is JUCE's: `<KEYMAPPINGS basedOnDefaults="1"> <MAPPING commandId="<hex>" description="..." key="ctrl + shift + F1"/> <UNMAPPING .../> </KEYMAPPINGS>`. The user's file is empty (defaults).
* Bindable commands (registered via ApplicationCommandManager 008ddcc0):
  * **Profiles** (00643640): category `"Profile Binds"`, description `"Select profile"`. One command per `*.goxlr` in profilePath, **commandId = index+1** in directory listing order. **INFERRED** fragility: adding or removing profiles shifts IDs.
  * **Routing** (0073be70): category `"RoutingTable"`, description `"Alter Routing Table"`, **commandId = 1000 + i**. There are 117 entries `"<Turn On|Turn Off|Toggle>:<Input>:<Output>"`.
    * Inputs: Mic, Chat, Music, Game, Console, Line In, System, Samples.
    * Outputs: Headphones, Broadcast Mix, Line Out, Chat Mic, Sampler.
    * Samples→Sampler is excluded, giving 39 pairs × 3.
    * Order: all Turn On (Mic/Headphones first), then Turn Off, then Toggle. The full ordered list is in scratch `routing_cmds.txt`; it is reproducible from the string order at 0073ada0.
  * JUCE defaults: Quit, and text editing.
* **INFERRED, no global hooks**: the binary imports no `RegisterHotKey`/`SetWindowsHookEx`. `GetAsyncKeyState` is used only inside JUCE key handling. So the bindings are ordinary JUCE key mappings and probably only work while the app window has focus.

### 3.2 Settings and files (OBSERVED)
* `%APPDATA%\TC-Helicon\GoXLR\GoXLR.settings` is a JUCE PropertiesFile (004f58c0: app "GoXLR", folder `TC-Helicon\GOXLR`, suffix "settings", "Preferences"). Keys seen:
  * `samplesPath, profilePath, micProfilesPath, presetPath, iconPath`
  * `lastLoadedProfile, LastLoadedMicProfile(+FullPath), isMicProfileDirty`
  * `exitBehaviour (Exit|Minimize; plus first_time), minimizeOnStart, mainWindowPos`
  * `connectedProdID, lastConnectedProdID (0x8fe0=36832 full, 0x8fe4 Mini), firstConnect`
  * `AutoCheckForUpdates, AnalyticsAsked, AnalyticsParticipate, TutorialRan, developerMode, languageCode`
  * `GoXLRColor (black|white)`
  * `setProfileOnShutdown, autoSave`
  * `AutoConnectToStreamdeck, ConnectStreamdeck, StreamdeckUsingTwoPCs, StreamdeckSecondPCName`
  * `recentProfiles`
* Other files: `GoXLR_RecentColours.settings`, `GoXLR_temp*.settings` (JUCE temp leftovers), `sampleTable.json`, `scribble1..4.png`, `LanguagePacks\*.tr`.
* Documents: `Documents\GoXLR\{Profiles,MicProfiles,Presets,Samples\Recorded,Icons}`.
* Default profiles are written on first run if missing (004f5fd0): `Default.goxlr, Default - Red, Default - Teal Blue, Default - Vaporwave, Sleep.goxlr`. On failure it shows "Error Writing Default Profiles".

### 3.3 Startup, tray, instance, exit, power
* **Autostart** is not done by the app. It never writes the registry (no RegSetValueEx import). The installer puts `C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Startup\GoXLR App.lnk` with no arguments (OBSERVED). `minimizeOnStart` controls start-to-tray.
* **Single instance**: `moreThanOneInstanceAllowed()` returns false (004f58a0). `anotherInstanceStarted` (004f7660) brings the existing window forward. JUCE handles this through its multiple-instance handler.
* **Tray**: GOXLRTrayIconComponent (juce SystemTrayIconComponent, Shell_NotifyIconW).
* **Close**: on first close (`exitBehaviour=first_time`) it asks "Would you like to exit the app or minimize it to the tray" (Close App / Minimize / Cancel) and remembers the answer. It also prompts if the mic profile is dirty (00674fe0: "Has unsaved changes…" Save As/Discard).
* **Shutdown** (004f71d0):
  1. If `autoSave`, save the current profile to `profilePath\lastLoadedProfile`.
  2. If `setProfileOnShutdown` is non-empty (the user has `Sleep.goxlr`), load that profile onto the device.
  3. Then restore the `lastLoadedProfile` setting to the previous name, so the next start reloads the user's real profile.
* **Sleep/wake**:
  * `suspended()` (004f70e0) closes the PlaybackEngine audio devices.
  * `resumed()` (004f7130) starts a **45 000 ms** timer before re-opening the PlaybackEngine, and reconnects the Stream Deck if `AutoConnectToStreamdeck`.
  * Other 45 s starts of the same engine: 00748bf0.
  * `systemRequestedQuit` (004f75a0) does some "GOXLR" folder housekeeping, then quits.

### 3.4 Device connect/disconnect (00724b30, OBSERVED)
* `"Connected:<pid>…"`:
  * parses the tokens; stores `connectedProdID`/`lastConnectedProdID` and `AppTree.ConnectedDeviceID`; 0x8fe4 sets the Mini flag;
  * loads `lastLoadedProfile` onto the device (0076b080) unless this is the first-connect path, restores the sampler (00746d50), then runs a full flush (00683aa0);
  * if `firstConnect`, shows MIC SETUP (006760b0) and clears the flag;
  * if `AutoCheckForUpdates`, runs the update check (007270e0);
  * sets `GoXLRColor` white or black from the hardware/serial tokens (white is matched against 4 short codes);
  * status shows "GoXLR connected via USB" or "GoXLR Mini connected via USB".
* `"Disconnected:"`: status text, clears `connectedProdID`, and marks the device not ready.
* Device access goes through Thesycon TUSBAudio (`TUSBAUDIO_*` dynamically loaded, 00622280). The mutex `Global\TCAT.Dice.Mutex.<id>` ("device mutex already held") gives exclusive access.

### 3.5 Stream Deck (plugin v0.19, OBSERVED from plugin files and app strings)
* **Topology**: the *plugin* (`GoXLRStreamDeckPlugin.exe`, websocketpp) runs a **WebSocket server on port 6805** (`GOXLRwsServer`). The *app* is the **client**: it connects to `ws://127.0.0.1:6805/?GOXLRApp`, or `ws://<StreamdeckSecondPCName>:6805/?GOXLRApp` when `StreamdeckUsingTwoPCs` (0067xxxx, 006756c0).
* The plugin is also an ordinary Stream Deck SDK v2 client (`-port -pluginUUID -registerEvent -info`). It **forwards SD SDK JSON events to the app unchanged**, and forwards whatever the app sends straight back to Stream Deck ("Forwarded to GoXLR Application", "OnMessage From GoXLR").
* When the app disconnects, the plugin sends the PI `{payload:{connectionStatus:0, message:"…"}}`. On reconnect it sends `connectionStatus:1`, which makes the PI reload.
* Actions (manifest):
  * `com.tchelicon.goxlr.profilechange`, settings `{SelectedProfile:"<name>"}` (PI dropdown).
  * `com.tchelicon.goxlr.routingtable`, settings `{RoutingInput, RoutingOutput, RoutingAction}`:
    * Inputs: Mic|Chat|Music|Game|Console|Line In|System|Samples
    * Outputs: Headphones|Broadcast Mix|Line Out|Chat Mic|Sampler
    * Actions: Turn On|Turn Off|Toggle
* App behaviour (0076ffd0, 00627570, 00771f90, 00772450):
  * keeps a `StreamdeckActionInstanceMap` of `{action, context, device}` from `willAppear`/`willDisappear` (and `populateFromJSONArray`);
  * on a key event, reads `payload.settings.SelectedProfile` and loads that profile, or builds `"<Action>:<Input>:<Output>"` and applies the routing change. Plugin names map to internal ones: Broadcast Mix↔Stream, Line Out↔LineOut, Samples↔sample/samples, Line In↔lineIn. Work is handed to the message thread with Win32 events;
  * sends `{"event":"sendToPropertyInspector","context":ctx,"action":"com.tchelicon.goxlr.profilechange","payload":{"Profiles":[...names...]}}` to fill the PI dropdown;
  * `sendMessageToAllInstancesOfAnAction` pushes SD `setState` (0/1) to every key of an action:
    * profile keys light when `lastLoadedProfile` == `SelectedProfile` (0076fa40);
    * routing keys update when a `mixerTree` property matching regex `[a-z]*[A-Z]*[a-z]*To[A-Z][a-z]*[A-Z]*[a-z]*` (e.g. `micToHP`) changes.
  * Plugin logs go to `…\TC-Helicon\GOXLR\SDPluginLogs\goxlrSDPluginLog*`.

### 3.6 HTTP (OBSERVED, WinINet through JUCE URL)
* **Update check**: `https://www.tc-helicon.com/FirmwareAssets/GOXLR/` + `UpdateManifest_v3.xml`.
  * Alternates exist under `https://mediadl.musictribe.com/media/PLM/sftp/incoming/hybris/import/FirmwareAssets/GOXLR/{LiveReleaseCandidate,LiveTestArea,AlphaTestLocation}`, selected by dev mode.
  * Manifest nodes: `GoXLRFirmwareUpdateInfo{version, optional, miniVersion, miniOptional}`, `appUpdateInfo{appVersion, appOptional, appFileName}`, `MiniFirmwareUpdateInfo`, `forceAppUpdate`.
  * Firmware files: `GOXLR/GoXLR_firmware.bin`, `GOXLR/GoXLR_MINI_firmware.bin`. Runs on connect when `AutoCheckForUpdates`=1.
* **Driver repair**: `https://mediadl.musictribe.com/.../goxlr/driverRepair/GoXLRDriverRepairManifest.xml` (and `betaDriverRepair/`).
* **Analytics** (opt-in `AnalyticsParticipate`): Google Analytics UA batch to `https://www.google-analytics.com/batch`, body `v=1&aip=1&tid=UA-140253642-10&cid=<id>&t=screenview&an=GoXLR_App&av=<ver>&cd=Main` plus events startup/appStarted, shutdown/appStopped, crash. Uses `analytics_events.xml` and the "GoogleAnalyticsThread". **The replacement can drop this.**
* Help links: go.tc-helicon.com/{discord, websupport, goxlrmanual, registergoxlr, goxlrYoutube, mucistribecommunity}.

---

## 4. Profiles
* A profile is a `.goxlr` archive containing `profile.xml`, scribble images, the `iconFile`, and sample/`track_` references. Import checks for unknown files (0063e260 "An unknown file was contained…"); samples are resolved through `sampleTable.json`. Encoding details are the other agents' work.
* Operations (BrowserComponent 00645630 etc.): Save (0063bf10, with overwrite confirm), New Profile / Rename (0063ade0, 00639f70), Duplicate, Delete (0063cbb0, single and multi confirm), Open containing folder. Every operation updates `lastLoadedProfile`. Load is 006410f0 (it also restores `selectedEffectBank`, `selectedContext`, `sampleStack`, `animationTree`, encoder positions) and posts "Profile Loaded".
* Last-used profile: the `lastLoadedProfile` setting, loaded on every device connect. Fallback name is `Default.goxlr`, which is recreated from embedded resources if missing.
* **Auto-save**: profiles are saved automatically only at shutdown, when `autoSave` is set. There is no evidence of a timer-based profile save.
* **Mic profiles** (`.goxlrMicProfile`, MicProfileManager): `LastLoadedMicProfile(+FullPath)` and an `isMicProfileDirty` flag. MicProfileSaveScheduler is a ValueTree listener plus Timer (00727c10). On changes to watched properties it restarts a timer with an interval from its own field (+0x14), then saves (INFERRED: debounced auto-save of the mic profile). Interval value: UNKNOWN. Exit prompt if dirty.

## 5. Continuous activity
* No fixed-rate device poll. Buttons, faders and encoders are event-driven (§1.1).
* Mic level meter: cmd **0x80c** (GetMicrophoneLevel, a 16-bit value) is polled by a LambdaRepeatingTimer (00687af0, 00677280) only while `pollMeterLevel` is set (Mic Setup / gain UI). The rate is UNKNOWN; the closure interval was not recovered.
* UI timers seen: 33 ms (00626920, 0066b230 animations/meters), 16 ms (routing UI 007394a0), 150 ms (sample preview playhead 00741ce0), 60 ms (0x3c, Mini only 00773f90), 250 ms (updater progress).
* The dirty-flag flush (00683aa0) is called synchronously after state changes, not on a timer.
* Sample rate: the app hard-codes **48 kHz** for analysis and recording. TUSBAUDIO_Get/SetSampleRate are loaded, but I found no app-side change logic (UNKNOWN).

## UNKNOWNs / gaps
1. Exact meaning of the LED byte values 1–4 and how the 24-byte index maps to buttons. Inferred from goxlr-utility, not verified by test.
2. The full FX-preset "save" flow after the 1.5 s hold (00677530 copies effects to preset; the confirm and cancel conditions are only partly decoded).
3. Mute volume save/restore details in 007806d0 (fields +0x28..+0x2b, +0x44, +0x78) and what `[+0x380]->vfn+0x10` sends (routing vs submix).
4. Meter poll interval; MicProfileSaveScheduler debounce interval.
5. What the device's `user:` event word encodes beyond bits 21–25 (USB agents own this). Which byte group in the 0x800 reply is encoders and which is faders: the code sends bytes 4..7 to the encoder handler.
6. Playback mode 5 (no UI string found; behaves like Play-Stop).
7. Whether hotkeys work unfocused. No global hook was found; needs a runtime test.
8. Fade length when less than 3 s remain, and the exact fade curve (AudioTrimmableSource not decoded).
