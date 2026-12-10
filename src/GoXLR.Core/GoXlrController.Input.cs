using GoXLR.Core.Profiles;
using GoXLR.Core.Protocol;

namespace GoXLR.Core;

public enum PadState { Empty, Loaded, Playing, Recording }

/// <summary>Sampler engine hooks (implemented by the service, which owns Windows audio).</summary>
public interface ISamplerHost
{
    PadState PadState(int bank, int pad);
    /// <summary>pressed=false is the release. Returns true if LEDs need refreshing.</summary>
    bool PadButton(int bank, int pad, bool pressed);
    void ClearPad(int bank, int pad);
}

public sealed partial class GoXlrController
{
    /// <summary>Button bit numbers in the 0x800 mask (FUN_0067fa00).</summary>
    static class Bit
    {
        public const int Fx1 = 0, Fx5 = 1, BankA = 2, PadTL = 3, Mute1 = 4, Fx2 = 5, Fx6 = 6, BankB = 7, PadTR = 8, Mute2 = 9,
            Fx3 = 10, Robot = 11, BankC = 12, PadBR = 13, Mute3 = 14, Fx4 = 15, Hardtune = 16, PadBL = 17, SampleClear = 18,
            Mute4 = 19, Megaphone = 20, FxMaster = 21, Bleep = 22, Cough = 23;

        public static readonly int[] FxBanks = { Fx1, Fx2, Fx3, Fx4, Fx5, Fx6 };
        public static readonly int[] Mutes = { Mute1, Mute2, Mute3, Mute4 };
        public static readonly int[] Banks = { BankA, BankB, BankC };
        public static readonly int[] Pads = { PadTL, PadTR, PadBL, PadBR };
    }

    /// <summary>Reads button mask, knob detents and fader positions (cmd 0x800, 12 bytes) and acts on changes.
    /// Returns true when anything visible changed.</summary>
    public bool Poll()
    {
        bool changed = ReadInputs(force: false);
        changed |= CheckHolds();
        return changed;
    }

    bool ReadInputs(bool force)
    {
        var r = _io.Transact(DeviceInit.CmdButtonStates, 0, ReadOnlySpan<byte>.Empty, 64);
        if (r.Length < 12) return false;
        uint mask = BitConverter.ToUInt32(r, 0);
        bool changed = false;

        if (!_haveInput || force)
        {
            // First read: adopt the hardware's current positions without acting on them.
            _lastMask = mask;
            Array.Copy(r, 4, _lastEncoders, 0, 4);
            Array.Copy(r, 8, _lastFaders, 0, 4);
            _haveInput = true;
            return false;
        }

        uint pressed = mask & ~_lastMask, released = _lastMask & ~mask;
        _lastMask = mask;
        for (int b = 0; b < 24; b++)
        {
            if ((pressed & (1u << b)) != 0) { OnPress(b); changed = true; }
            if ((released & (1u << b)) != 0) { OnRelease(b); changed = true; }
        }

        for (int i = 0; i < 4; i++)
        {
            if (!IsMini && r[4 + i] != _lastEncoders[i]) { _lastEncoders[i] = r[4 + i]; OnEncoder(i, (sbyte)r[4 + i]); changed = true; }
            if (r[8 + i] != _lastFaders[i]) { _lastFaders[i] = r[8 + i]; OnFader(i, r[8 + i]); changed = true; }
        }
        return changed;
    }

    // --------------------------------------------------------------- press / release

    void OnPress(int bit)
    {
        int fx = Array.IndexOf(Bit.FxBanks, bit);
        int mute = Array.IndexOf(Bit.Mutes, bit);
        int bank = Array.IndexOf(Bit.Banks, bit);
        int pad = Array.IndexOf(Bit.Pads, bit);

        if (bank >= 0)
        {
            _sampleBank = bank;
            Raise("sampleBank" + "ABC"[bank], true, true);
            SendButtonStates();
        }
        else if (fx >= 0)
        {
            // Hold 1.5 s arms "save current effects into this preset"; a tap selects/loads it on release.
            _holdStart[bit] = DateTime.UtcNow;
        }
        else if (mute >= 0)
        {
            if (_muteState[mute] != 2) _holdStart[bit] = DateTime.UtcNow;
        }
        else if (bit == Bit.Cough)
        {
            if (_coughToggle) { if (_muteState[4] != 2) _holdStart[bit] = DateTime.UtcNow; }
            else { _muteState[4] = 1; ApplyMute(4); Raise("muteChat", true, false); }
        }
        else if (bit == Bit.FxMaster) { _fxOn = !_fxOn; EffectsToggled("fxClear"); }
        else if (bit == Bit.Megaphone) { _megaphoneOn = !_megaphoneOn; EffectsToggled("megaphoneEffect"); }
        else if (bit == Bit.Robot) { _robotOn = !_robotOn; EffectsToggled("robotEffect"); }
        else if (bit == Bit.Hardtune) { _hardtuneOn = !_hardtuneOn; EffectsToggled("hardtuneEffect"); }
        else if (bit == Bit.SampleClear)
        {
            _sampleClearArmed = !_sampleClearArmed;
            Raise("sampleClear", true, false);
            SendButtonStates();
        }
        else if (bit == Bit.Bleep)
        {
            _bleepHeld = true;
            ApplyMicMuteParam();
            SendButtonStates();
            Raise("swear", true, false);
        }
        else if (pad >= 0)
        {
            if (_sampleClearArmed)
            {
                _sampleClearArmed = false;
                Sampler?.ClearPad(_sampleBank, pad);
            }
            else Sampler?.PadButton(_sampleBank, pad, true);
            Raise(Ids.SamplePads[pad], true, false);
            SendButtonStates();
        }
    }

    void OnRelease(int bit)
    {
        int fx = Array.IndexOf(Bit.FxBanks, bit);
        int mute = Array.IndexOf(Bit.Mutes, bit);
        int pad = Array.IndexOf(Bit.Pads, bit);
        _holdStart.Remove(bit);
        bool heldFired = _holdFired.Remove(bit);

        if (fx >= 0)
        {
            if (heldFired) return;                        // the hold already acted
            if (_armedSaveBank == fx) { SaveEffectsToBank(fx); _armedSaveBank = -1; SendButtonStates(); return; }
            _armedSaveBank = -1;
            SelectEffectBank(fx);
        }
        else if (mute >= 0)
        {
            if (heldFired) return;
            _muteState[mute] = _muteState[mute] == 0 ? 1 : 0;   // tap: 0->1, 1->0, 2->0
            ApplyMute(mute);
            Raise("mute" + (mute + 1), false, true);
        }
        else if (bit == Bit.Cough)
        {
            if (_coughToggle)
            {
                if (heldFired) return;
                _muteState[4] = _muteState[4] == 0 ? 1 : 0;
            }
            else _muteState[4] = 0;
            ApplyMute(4);
            Raise("muteChat", false, true);
        }
        else if (bit == Bit.Bleep)
        {
            _bleepHeld = false;
            ApplyMicMuteParam();
            SendButtonStates();
            Raise("swear", false, false);
        }
        else if (pad >= 0)
        {
            if (Sampler?.PadButton(_sampleBank, pad, false) == true) SendButtonStates();
            Raise(Ids.SamplePads[pad], false, false);
        }
    }

    bool CheckHolds()
    {
        if (_holdStart.Count == 0) return false;
        bool changed = false;
        var now = DateTime.UtcNow;
        foreach (var (bit, t) in _holdStart.ToArray())
        {
            if ((now - t).TotalMilliseconds < HoldMs) continue;
            _holdStart.Remove(bit);
            _holdFired.Add(bit);
            changed = true;
            int fx = Array.IndexOf(Bit.FxBanks, bit);
            int mute = Array.IndexOf(Bit.Mutes, bit);
            if (fx >= 0)
            {
                // Blink; the release of this hold is ignored (held flag), and the next tap on this bank saves into it.
                _armedSaveBank = fx;
                SendButtonStates();
            }
            else if (mute >= 0)
            {
                _muteState[mute] = _muteState[mute] == 2 ? 0 : 2;   // hold: 0/1 -> 2 (mute all), 2 -> 0
                ApplyMute(mute);
                Raise("mute" + (mute + 1), true, true);
            }
            else if (bit == Bit.Cough && _coughToggle)
            {
                _muteState[4] = _muteState[4] == 2 ? 0 : 2;
                ApplyMute(4);
                Raise("muteChat", true, true);
            }
        }
        return changed;
    }

    void EffectsToggled(string element)
    {
        SendEffects(BlockParams());
        if (element == "hardtuneEffect" || element == "fxClear") SendEncoders();
        SendButtonStates();
        Raise(element, true, true);
    }

    void SelectEffectBank(int bank)
    {
        ApplyEffectBank(bank);
        SendButtonStates();
        Raise(Ids.EffectBanks[bank], false, true);
    }

    // --------------------------------------------------------------- knobs and faders

    void OnEncoder(int encoder, sbyte detent)
    {
        int knob = encoder == 0 && _hardtuneOn && _fxOn ? detent * 12 : detent;
        _knob[encoder] = knob;
        var (tree, attr) = encoder switch
        {
            0 => ("pitchEncoder", "PITCH_KNOB_POSITION"),
            1 => ("genderEncoder", "GENDER_KNOB_POSITION"),
            2 => ("reverbEncoder", "REVERB_KNOB_POSITION"),
            _ => ("echoEncoder", "DELAY_KNOB_POSITION"),
        };
        BankPreset(tree, _effectBank)?.SetAttributeValue(attr, knob);
        SendEffects(KnobParams());
        Raise(tree, true, true);
    }

    void OnFader(int fader, byte position)
    {
        // The device applies the fader to the assigned channel itself; mirror it into our model/profile.
        var ch = _faders[fader];
        // Muted to everything: the mixer reports its own slide down to 0 after the volume is zeroed
        // (seen in the log as a burst of fader reports right after the mute press). Those reports
        // are not user moves, so they must not overwrite the level that unmute restores.
        if (_muteZeroed[fader]) return;
        _volume[0, (int)ch] = position;
        Raise("FaderMeter" + fader, true, true);
    }

    void Raise(string button, bool pressed, bool profile) => ButtonEvent?.Invoke(new ButtonEvent(button, pressed, profile));

    // --------------------------------------------------------------- preset save

    void SaveEffectsToBank(int bank)
    {
        // The live effect values are the active bank's preset nodes; copy them into the target bank.
        if (_profile == null || bank == _effectBank) return;
        foreach (var tree in EffectPreset.EffectTrees)
        {
            var src = BankPreset(tree, _effectBank);
            var dst = BankPreset(tree, bank);
            if (src == null || dst == null) continue;
            dst.ReplaceAttributes(src.Attributes().Select(a => new System.Xml.Linq.XAttribute(a)));
        }
        var srcName = _profile.Get(Ids.EffectBanks[_effectBank], Ids.EffectBanks[_effectBank] + "Name");
        if (srcName != null) _profile.Set(Ids.EffectBanks[bank], Ids.EffectBanks[bank] + "Name", srcName);
        Raise(Ids.EffectBanks[bank], false, true);
    }
}
