# First run on the real GoXLR – checklist

Everything below was verified offline (117 self-tests, mock mode in the browser) and with one passive
check against the real driver: POV-XLR found the mixer, built the exact device-lock name the
official app uses, saw the official app holding it, and backed off without sending anything.
**No command has been sent to the mixer yet.** These steps are the first real test.

Safe to try: nothing here touches firmware. If anything misbehaves, Exit POV-XLR from the tray
and start the official app again; it re-sends your whole profile on connect.

## 0. Hand over the mixer
- [ ] Close the official GoXLR App completely (tray icon → Exit).
- [ ] Run `dist\POV-XLR.exe`. The status should read `Connected: GoXLR (<firmware>)`.
  - If it says the official app is using the mixer, it is still running somewhere.
  - If it says `Init failed` or `device lost`, send me `%LOCALAPPDATA%\GoXLRControl\service.log`.

## 1. Basics (should match your Default profile)
- [ ] Faders move audio for Mic / Music / Voice Chat / System as before.
- [ ] Button colours look like they did in the official app.
- [ ] Mixer → move a channel slider in the panel; the level changes.
- [ ] Move a physical fader; the matching slider in the panel follows.
- [ ] Routing → toggle a cell (e.g. Music → Broadcast Stream) and check in OBS/Discord.

## 2. Mutes and cough
- [ ] Tap a fader mute button: mutes to its target (Mute All by default); tap again unmutes.
- [ ] Hold it 1.5 s: mutes to all and the button blinks; release does nothing; tap clears it.
- [ ] Set Fader 2 mute to "Mute to Stream" → tap → audio leaves the stream only.
- [ ] Cough button: in your profile it is "mute while held". Hold → mic muted, release → live.
- [ ] Bleep button: hold → bleep plays/mic replaced; release → normal.

## 3. Effects (one value here is unverified)
- [ ] Press FX. **If effects turn OFF when the FX light is ON (inverted)**, tell me – the polarity of the
      device's BLOCK_* effect switches could not be read from the binary. It is one setting to flip
      (`GoXlrController.BlockOneMeansEnabled`).
- [ ] Turn the Reverb / Echo / Pitch / Gender knobs; the effect changes and the panel follows.
- [ ] Press preset buttons 1–6; the sound and button lights change.
- [ ] Megaphone / Robot / Hard Tune buttons toggle.
- [ ] Hold a preset button 1.5 s (it blinks), then tap it: current effects are saved into it.

## 4. Mic
- [ ] Mic tab shows your mic type and gain. Change gain a few dB and back.
- [ ] Gate threshold / EQ changes are audible.

## 5. Sampler
- [ ] Hold an empty pad: it records from the Sample mix while held (pad blinks red/flashes).
- [ ] Tap the pad: plays back. A new file appears in `Documents\GoXLR\Samples\Recorded`.
- [ ] Sampler tab → Add a sample to a pad, set the mode, press the pad.

## 6. Background behaviour
- [ ] Close the control panel window. Faders, mutes, effects and the sampler keep working.
- [ ] Reopen it from the tray icon (double-click).
- [ ] Unplug and replug the GoXLR: status goes to "Disconnected – retrying", then reconnects and re-applies.
- [ ] Settings → add a hotkey, use it while another app is focused.
- [ ] If you use the Stream Deck plugin: profile and routing keys work once the official app is closed.

## Known gaps to look at together
- BLOCK_* polarity (step 3).
- Lighting animation mode names (only "off" = 5 is known).
- Scribble strip images are not sent (format not decoded).
- Sample tracks added here use a best-guess XML layout; the official app may not show them.
