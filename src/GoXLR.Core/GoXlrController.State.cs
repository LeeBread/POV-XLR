using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using GoXLR.Core.Profiles;
using GoXLR.Core.Protocol;
using GoXLR.Core.Transport;

namespace GoXLR.Core;

public sealed partial class GoXlrController
{
    MicProfile? _mic;
    public string Serial { get; private set; } = "";
    internal void SetSerial(string s) => Serial = s;

    // ===================================================================== mic profile

    /// <summary>UI-only or simple-mode macro keys that have no device parameter.</summary>
    static readonly HashSet<string> MicUiOnly = new(StringComparer.Ordinal)
    {
        "MIC_GATE_MACRO_AMOUNT", "MIC_BASS_MACRO", "MIC_MID_MACRO", "MIC_TREBLE_MACRO", "MIC_COMP_MACRO",
    };

    public void ApplyMicProfile(MicProfile mic)
    {
        _mic = mic;
        SendMicSetup();
        SendMicDsp(mic.Values(MicProfile.DspTree));
    }

    void SendMicSetup()
    {
        if (_mic == null) return;
        int type = (int)_mic.Get(MicProfile.SetupTree, "MIC_TYPE");
        uint dyn = (uint)(long)_mic.Get(MicProfile.SetupTree, "DYNAMIC_MIC_GAIN");
        uint con = (uint)(long)_mic.Get(MicProfile.SetupTree, "CONDENSER_MIC_GAIN");
        uint trs = (uint)(long)_mic.Get(MicProfile.SetupTree, "TRS_MIC_GAIN");
        var items = new List<(uint, uint)> { (MicKeys.MicType, (uint)(type == 2 ? 0 : type)) };
        switch (type)
        {
            case 0: items.Add((MicKeys.GainDynamic, dyn)); break;
            case 1: items.Add((MicKeys.GainCondenser, con)); break;
            default: items.Add((MicKeys.GainDynamic, dyn)); items.Add((MicKeys.GainCondenser, con)); items.Add((MicKeys.GainTrs, trs)); break;
        }
        SendMicParams(items);
    }

    /// <summary>Bleep level the official app sends; it is not stored in any profile.</summary>
    const int DefaultBleepDb = -9;
    /// <summary>Compressor ratio slider index -> ratio (index 9 = 4.0 confirmed by capture).</summary>
    static readonly float[] CompRatios = { 1.0f, 1.1f, 1.2f, 1.4f, 1.6f, 1.8f, 2.0f, 2.5f, 3.2f, 4.0f, 5.6f, 8.0f, 16.0f, 32.0f, 64.0f };

    void SendMicDsp(IEnumerable<(string Key, double Value)> values)
    {
        var all = values.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
        var items = new List<(uint, int)>();
        foreach (var (name, v) in all)
        {
            if (MicUiOnly.Contains(name) || name.StartsWith("MIC_MINI_", StringComparison.Ordinal)) continue;
            if (!EffectKeys.ByName.TryGetValue(name, out var key)) continue;
            // The official app reads frequencies as integers first ("31.5" -> 31 -> 15), confirmed by capture.
            int dv = name.EndsWith("_F", StringComparison.Ordinal) && name.StartsWith("MIC_EQ_", StringComparison.Ordinal)
                ? Encodings.EqFrequency(Math.Truncate(v))
                : name == "MIC_GATE_ATTEN" ? Encodings.GateAttenuation(v)
                : (int)Math.Truncate(v);
            items.Add((key, dv));
        }
        // Values the official app always sends with the mic DSP block (capture of GoXLR App 1.6.4).
        foreach (var band in new[] { "31.5HZ", "63HZ", "125HZ", "250HZ", "500HZ", "1KHZ", "2KHZ", "4KHZ", "8KHZ", "16KHZ" })
            if (!all.ContainsKey($"MIC_EQ_{band}_BW")) items.Add((EffectKeys.ByName[$"MIC_EQ_{band}_BW"], 16));
        if (!all.ContainsKey("MIC_GATE_MODE")) items.Add((EffectKeys.ByName["MIC_GATE_MODE"], 2));
        if (!all.ContainsKey("MIC_GATE_AMOUNT")) items.Add((EffectKeys.ByName["MIC_GATE_AMOUNT"], 0));
        items.Add((EffectKeys.ByName["BLEEP_LEVEL"], DefaultBleepDb));
        items.Add((0u, 0));
        SendEffects(items);
        SendMicFloatParams(all);
    }

    /// <summary>
    /// Second mic block (0x80b) with packed keys and IEEE float values, sent by the official app on
    /// the full-size GoXLR too. Keys are the documented packed ids minus 1 (confirmed by capture).
    /// </summary>
    void SendMicFloatParams(Dictionary<string, double> v)
    {
        double Get(string k, double d = 0) => v.TryGetValue(k, out var x) ? x : d;
        uint F(double x) => BitConverter.SingleToUInt32Bits((float)x);
        int type = _mic == null ? 0 : (int)_mic.Get(MicProfile.SetupTree, "MIC_TYPE");
        var items = new List<(uint, uint)>
        {
            (MicKeys.MicType, (uint)(type == 2 ? 0 : type)),
            (0x30200, F(Get("MIC_GATE_THRESOLD"))),
            (0x30400, F(Get("MIC_GATE_ATTACK"))),
            (0x30600, F(Get("MIC_GATE_RELEASE"))),
            (0x30900, F(Encodings.GateAttenuation(Get("MIC_GATE_ATTEN")))),
        };
        string[][] mini = { new[] { "90HZ", "250HZ", "500HZ" }, new[] { "1KHZ", "3KHZ", "8KHZ" } };
        for (int g = 0; g < 2; g++)
            for (int b = 0; b < 3; b++)
            {
                uint baseKey = (uint)(0x40000 + g * 0x10000 + b * 3);
                var band = mini[g][b];
                items.Add((baseKey, F(Get($"MIC_MINI_EQ_{band}_F"))));
                items.Add((baseKey + 1, F(Get($"MIC_MINI_EQ_{band}_GAIN"))));
                items.Add((baseKey + 2, F(Get($"MIC_MINI_EQ_{band}_BW", 13))));
            }
        int ratio = (int)Math.Clamp(Get("MIC_COMP_RATIO"), 0, CompRatios.Length - 1);
        items.Add((0x60200, F(Get("MIC_COMP_THRESHOLD"))));
        items.Add((0x60300, F(CompRatios[ratio])));
        items.Add((0x60400, F(Get("MIC_COMP_ATTACK"))));
        items.Add((0x60600, F(Get("MIC_COMP_RELEASE"))));
        items.Add((0x60700, F(Get("MIC_COMP_MAKEUPGAIN"))));
        items.Add((0x70100, F(DefaultBleepDb * 65536.0)));
        SendMicParams(items);
    }

    // ===================================================================== ops from the panel

    /// <summary>Applies one change requested by the control panel. Returns false for unknown ops.</summary>
    public bool ApplyOp(JsonObject op, ProfileArchive? profile)
    {
        if (profile != null && !ReferenceEquals(profile, _profile)) _profile = profile;
        var p = _profile;
        string kind = (string?)op["op"] ?? "";
        switch (kind)
        {
            case "setVolume":
            {
                var ch = ParseChannel(op["channel"]);
                byte v = (byte)Math.Clamp((int)op["value"]!, 0, 255);
                int mix = (int?)op["mix"] ?? 0;
                SendVolume(mix, ch, v, force: true);
                var stem = Ids.LevelAttrs.First(l => l.Ch == ch).Stem;
                p?.Set(mix == 0 ? "mixerTree" : "submixerTree", stem + "Level", v);
                return true;
            }
            case "setRoute":
            {
                var input = Ids.RoutingInputs.First(i => i.Stem == (string)op["input"]!);
                var output = Ids.RoutingOutputs.First(o => o.Stem == (string)op["output"]!);
                ushort v = (bool)op["on"]! ? Ids.RouteOn : (ushort)0;
                _routeBase[input.Row, output.Col] = v;
                _routeBase[input.Row + 1, output.Col + 1] = v;
                p?.Set("mixerTree", input.Stem + "To" + output.Stem, v);
                ApplyMuteRouting();
                return true;
            }
            case "setFader":
            {
                int f = (int)op["fader"]!;
                var ch = ParseChannel(op["channel"]);
                _faders[f] = ch;
                SendFaderAssign(f);
                p?.Set("FaderMeter" + f, $"FaderMeter{f}listIndex", Array.IndexOf(Ids.FaderListIndexToChannel, ch));
                ApplyMute(f);
                return true;
            }
            case "setFaderDisplay":
            {
                int f = (int)op["fader"]!;
                var style = (string)op["style"]!;
                _faderDisplay[f] = Encodings.FaderDisplay(style);
                SendFaderDisplay(f);
                p?.Set("FaderMeter" + f, $"FaderMeter{f}Display", style);
                return true;
            }
            case "setMute":
            {
                int m = MuteIndex(op["target"]);
                _muteState[m] = Math.Clamp((int)op["state"]!, 0, 2);
                ApplyMute(m);
                return true;
            }
            case "setMuteFunction":
            {
                int m = MuteIndex(op["target"]);
                _muteFunction[m] = Math.Clamp((int)op["function"]!, 0, 4);
                if (m < 4) p?.Set("mute" + (m + 1), $"mute{m + 1}Function", Ids.MuteFunctions[_muteFunction[m]]);
                else p?.Set("muteChat", "coughButtonMuteSourceSelection", _muteFunction[m]);
                ApplyMute(m);
                return true;
            }
            case "setCoughMode":
                _coughToggle = (bool)op["toggle"]!;
                p?.Set("muteChat", "coughButtonToggleSetting", _coughToggle ? 1 : 0);
                return true;
            case "setColour":
            {
                var el = (string)op["element"]!;
                int slot = (int?)op["slot"] ?? 0;
                var hex = ((string)op["value"]!).TrimStart('#');
                if (hex.Length == 6) hex = "FF" + hex;
                p?.Set(el, $"{el}colour{slot}", hex.ToUpperInvariant());
                if (p != null) LoadColours(p);
                _io.Transact(Cmd.Colours, 0, ColourBytes());
                return true;
            }
            case "setOffStyle":
            {
                var el = (string)op["element"]!;
                p?.Set(el, el + "offStyle", (string)op["value"]!);
                if (p != null) LoadColours(p);
                _io.Transact(Cmd.Colours, 0, ColourBytes());
                SendButtonStates();
                return true;
            }
            case "setAllColours":
            {
                // Paint every button/fader/encoder with one colour (convenience; official "global colour").
                var hex = ((string)op["value"]!).TrimStart('#');
                if (hex.Length == 6) hex = "FF" + hex;
                if (p == null) return true;
                foreach (var el in p.Root.Elements())
                    foreach (var a in el.Attributes().Where(a => a.Name.LocalName.EndsWith("colour0")).ToList())
                        a.Value = hex.ToUpperInvariant();
                LoadColours(p);
                _io.Transact(Cmd.Colours, 0, ColourBytes());
                return true;
            }
            case "setAnimation":
                p?.Set("animationTree", "animationMode", (int)op["mode"]!);
                SendAnimation();
                return true;
            case "setEffectBank":
                SelectEffectBank(Math.Clamp((int)op["bank"]!, 0, 5));
                return true;
            case "setEffectToggle":
            {
                bool on = (bool)op["on"]!;
                var name = (string)op["name"]!;
                switch (name)
                {
                    case "fx": _fxOn = on; break;
                    case "megaphone": _megaphoneOn = on; break;
                    case "robot": _robotOn = on; break;
                    case "hardtune": _hardtuneOn = on; break;
                    default: return false;
                }
                EffectsToggled(name == "fx" ? "fxClear" : name + "Effect");
                return true;
            }
            case "setEffectParam":
            {
                var tree = (string)op["tree"]!;
                var attr = (string)op["attr"]!;
                int v = (int)op["value"]!;
                BankPreset(tree, _effectBank)?.SetAttributeValue(attr, v);
                if (attr.EndsWith("_KNOB_POSITION") || attr is "PITCH_RANGE" or "GENDER_RANGE" or "HARDTUNE_SOURCE")
                    ApplyEffectBank(_effectBank);
                else SendEffect(attr, v);
                return true;
            }
            case "setHardtuneSource":
            {
                var src = (string)op["source"]!;
                BankPreset("hardtuneEffect", _effectBank)?.SetAttributeValue("HARDTUNE_SOURCE", src);
                _hardtuneSource = src;
                ApplyHardtuneSource();
                return true;
            }
            case "loadPresetIntoBank":
            {
                // Handled by the service, which reads the file; it passes the parsed preset here.
                return false;
            }
            case "setSampleBank":
                _sampleBank = Math.Clamp((int)op["bank"]!, 0, 2);
                SendButtonStates();
                return true;
            case "setMicParam":
            {
                if (_mic == null) return true;
                var key = (string)op["key"]!;
                double v = (double)op["value"]!;
                var tree = key is "MIC_TYPE" or "DYNAMIC_MIC_GAIN" or "CONDENSER_MIC_GAIN" or "TRS_MIC_GAIN"
                    ? MicProfile.SetupTree : MicProfile.DspTree;
                _mic.Set(tree, key, v);
                if (tree == MicProfile.SetupTree) SendMicSetup();
                else SendMicDsp(new[] { (key, v) });
                return true;
            }
            case "pressButton":
            {
                // Lets the panel drive the same logic as the hardware buttons.
                int bit = (int)op["bit"]!;
                OnPress(bit);
                if ((bool?)op["release"] ?? true) OnRelease(bit);
                return true;
            }
        }
        return false;
    }

    /// <summary>Loads an effects .preset into a bank (the official app's "load preset into bank").</summary>
    public void LoadPresetIntoBank(int bank, EffectPreset preset)
    {
        if (_profile == null) return;
        foreach (var tree in EffectPreset.EffectTrees)
        {
            var src = preset.Root.Element(tree);
            var dst = BankPreset(tree, bank);
            if (src == null || dst == null) continue;
            foreach (var a in src.Attributes()) dst.SetAttributeValue(a.Name, a.Value);
        }
        _profile.Set(Ids.EffectBanks[bank], Ids.EffectBanks[bank] + "Name", preset.Name);
        if (bank == _effectBank) ApplyEffectBank(bank);
    }

    /// <summary>Same as LoadPresetIntoBank, for a profile that is not on a device.</summary>
    public void LoadPresetIntoBankOffline(ProfileArchive p, int bank, EffectPreset preset)
    {
        _profile = p;
        foreach (var tree in EffectPreset.EffectTrees)
        {
            var src = preset.Root.Element(tree);
            var dst = BankPreset(tree, bank);
            if (src == null || dst == null) continue;
            foreach (var a in src.Attributes()) dst.SetAttributeValue(a.Name, a.Value);
        }
        p.Set(Ids.EffectBanks[bank], Ids.EffectBanks[bank] + "Name", preset.Name);
    }

    /// <summary>Re-sends button LEDs (used when the sampler changes pad states).</summary>
    public void RefreshButtons() => SendButtonStates();

    static Channel ParseChannel(JsonNode? n)
    {
        if (n is JsonValue v && v.TryGetValue<int>(out var i)) return (Channel)i;
        var s = (string?)n ?? "";
        if (Enum.TryParse<Channel>(s, true, out var c)) return c;
        var stem = Ids.LevelAttrs.FirstOrDefault(l => l.Stem.Equals(s, StringComparison.OrdinalIgnoreCase));
        return stem.Stem != null ? stem.Ch : throw new ArgumentException("unknown channel " + s);
    }

    static int MuteIndex(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s)
            ? (s == "cough" ? 4 : Math.Clamp(int.Parse(s, CultureInfo.InvariantCulture), 0, 3))
            : Math.Clamp((int)n!, 0, 3);

    // ===================================================================== state out

    public JsonObject StateJson()
    {
        var p = _profile;
        var o = new JsonObject();

        var channels = new JsonObject();
        foreach (var (stem, ch) in Ids.LevelAttrs)
            channels[stem] = new JsonObject { ["id"] = (int)ch, ["level"] = _volume[0, (int)ch], ["submix"] = _volume[1, (int)ch] };
        o["channels"] = channels;

        var routing = new JsonObject();
        foreach (var input in Ids.RoutingInputs)
        {
            var row = new JsonObject();
            foreach (var output in Ids.RoutingOutputs)
                row[output.Stem] = _routeBase[input.Row, output.Col] != 0;
            routing[input.Stem] = row;
        }
        o["routing"] = routing;
        o["routingInputs"] = new JsonArray(Ids.RoutingInputs.Select(i => (JsonNode)new JsonObject { ["stem"] = i.Stem, ["name"] = i.Name }).ToArray());
        o["routingOutputs"] = new JsonArray(Ids.RoutingOutputs.Select(i => (JsonNode)new JsonObject { ["stem"] = i.Stem, ["name"] = i.Name }).ToArray());

        var faders = new JsonArray();
        for (int i = 0; i < 4; i++)
        {
            var stem = Ids.LevelAttrs.First(l => l.Ch == _faders[i]).Stem;
            faders.Add(new JsonObject
            {
                ["channel"] = stem,
                ["display"] = p?.Get("FaderMeter" + i, $"FaderMeter{i}Display") ?? "TWO COLOR",
                ["mute"] = _muteState[i],
                ["muteFunction"] = _muteFunction[i],
                ["label"] = p?.Get("scribble" + (i + 1), $"scribble{i + 1}string1") ?? "",
                ["colour"] = p?.Get("FaderMeter" + i, $"FaderMeter{i}colour1") ?? "FF00FFFF",
                ["colourBottom"] = p?.Get("FaderMeter" + i, $"FaderMeter{i}colour0") ?? "00000000",
            });
        }
        o["faders"] = faders;
        o["cough"] = new JsonObject { ["mute"] = _muteState[4], ["muteFunction"] = _muteFunction[4], ["toggle"] = _coughToggle };
        o["bleep"] = _bleepHeld;

        var banks = new JsonArray();
        for (int i = 0; i < 6; i++) banks.Add(p?.Get(Ids.EffectBanks[i], Ids.EffectBanks[i] + "Name") ?? $"Preset {i + 1}");
        o["effects"] = new JsonObject
        {
            ["bank"] = _effectBank,
            ["bankNames"] = banks,
            ["fx"] = _fxOn, ["megaphone"] = _megaphoneOn, ["robot"] = _robotOn, ["hardtune"] = _hardtuneOn,
            ["knobs"] = new JsonObject
            {
                ["pitch"] = _knob[0], ["gender"] = _knob[1], ["reverb"] = _knob[2], ["echo"] = _knob[3],
                ["pitchRange"] = _pitchRange, ["genderRange"] = _genderRange,
            },
            ["hardtuneSource"] = _hardtuneSource,
            ["params"] = EffectParamsJson(),
            ["armedSaveBank"] = _armedSaveBank,
        };
        o["sampler"] = new JsonObject
        {
            ["bank"] = _sampleBank,
            ["clearArmed"] = _sampleClearArmed,
            ["pads"] = new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode)(Sampler?.PadState(_sampleBank, i) ?? PadState.Empty).ToString()).ToArray()),
        };
        o["lighting"] = LightingJson();
        o["animation"] = p?.GetInt("animationTree", "animationMode", 5) ?? 5;
        o["buttons"] = new JsonArray(_buttons.Select(b => (JsonNode)(int)b).ToArray());
        o["firmware"] = FirmwareText;
        o["serial"] = Serial;
        return o;
    }

    JsonObject EffectParamsJson()
    {
        var o = new JsonObject();
        foreach (var tree in EffectPreset.EffectTrees)
        {
            var n = new JsonObject();
            var preset = BankPreset(tree, _effectBank);
            if (preset != null)
                foreach (var a in preset.Attributes())
                    n[a.Name.LocalName] = double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : a.Value;
            o[tree] = n;
        }
        return o;
    }

    static readonly string[] LightingElements =
    {
        "mute1", "mute2", "mute3", "mute4", "muteChat", "swear", "fxClear", "megaphoneEffect", "robotEffect", "hardtuneEffect",
        "effects1", "effects2", "effects3", "effects4", "effects5", "effects6",
        "sampleBankA", "sampleBankB", "sampleBankC", "sampleTopLeft", "sampleTopRight", "sampleBottomLeft", "sampleBottomRight", "sampleClear",
        "pitchEncoder", "genderEncoder", "reverbEncoder", "echoEncoder",
        "FaderMeter0", "FaderMeter1", "FaderMeter2", "FaderMeter3", "scribble1", "scribble2", "scribble3", "scribble4", "logoX",
    };

    JsonObject LightingJson()
    {
        var o = new JsonObject();
        if (_profile == null) return o;
        foreach (var el in LightingElements)
        {
            var e = new JsonObject();
            for (int s = 0; s < 3; s++)
                if (_profile.Get(el, $"{el}colour{s}") is { } c) e["colour" + s] = c;
            if (_profile.Get(el, el + "offStyle") is { } os) e["offStyle"] = os;
            o[el] = e;
        }
        return o;
    }

    /// <summary>State for a profile when no device is connected (used by the panel to show the profile).</summary>
    public static JsonObject ProfileJson(ProfileArchive p)
    {
        var c = new GoXlrController(new MockDcpTransport());
        c.ApplyProfile(p.Clone());
        return c.StateJson();
    }

    // ===================================================================== state -> profile

    /// <summary>Writes runtime state (mutes, toggles, banks, fader levels) back into the profile, like the
    /// official app's auto-save.</summary>
    public void WriteStateToProfile(ProfileArchive p)
    {
        foreach (var (stem, ch) in Ids.LevelAttrs)
            p.Set("mixerTree", stem + "Level", _volume[0, (int)ch]);
        for (int m = 0; m < 4; m++)
        {
            var el = "mute" + (m + 1);
            p.Set(el, el + "state", _muteState[m]);
            p.Set(el, el + "prevLevel", _preMuteLevel[m]);
        }
        p.Set("muteChat", "muteChatstate", _muteState[4]);
        p.Set("fxClear", "fxClearstate", _fxOn ? 1 : 0);
        p.Set("megaphoneEffect", "megaphoneEffectstate", _megaphoneOn ? 1 : 0);
        p.Set("robotEffect", "robotEffectstate", _robotOn ? 1 : 0);
        p.Set("hardtuneEffect", "hardtuneEffectstate", _hardtuneOn ? 1 : 0);
        BankPreset("megaphoneEffect", _effectBank)?.SetAttributeValue("megaphoneEffectstate", _megaphoneOn ? 1 : 0);
        BankPreset("robotEffect", _effectBank)?.SetAttributeValue("robotEffectstate", _robotOn ? 1 : 0);
        BankPreset("hardtuneEffect", _effectBank)?.SetAttributeValue("hardtuneEffectstate", _hardtuneOn ? 1 : 0);
        for (int i = 0; i < 6; i++) p.Set(Ids.EffectBanks[i], Ids.EffectBanks[i] + "state", i == _effectBank ? 1 : 0);
        p.Set("selectedContext", "selectedEffectBank", Ids.EffectBanks[_effectBank]);
        for (int i = 0; i < 3; i++) p.Set(Ids.SampleBanks[i], Ids.SampleBanks[i] + "state", i == _sampleBank ? 1 : 0);
        p.Set("selectedContext", "selectedSampleStack", "sampleStack" + "ABC"[_sampleBank]);
    }

    /// <summary>Test hook: the last routing values sent to the device.</summary>
    internal ushort RoutingSent(int row, int col) => _routeSent[row, col];
    internal int MuteState(int m) => _muteState[m];
    internal XElement? TestBankPreset(string tree, int bank) => BankPreset(tree, bank);
}
