using System.Globalization;
using System.Buffers.Binary;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using GoXLR.Core.Profiles;
using GoXLR.Core.Protocol;
using GoXLR.Core.Transport;

namespace GoXLR.Core;

public sealed record ButtonEvent(string Button, bool Pressed, bool ChangesProfile);

/// <summary>
/// The full-size GoXLR's control logic: turns a profile into device commands, keeps a model of
/// what the device has been told, reads buttons/faders/knobs, and runs the press/hold behaviour
/// that the official app implements on the PC side.
/// </summary>
public sealed partial class GoXlrController
{
    public const int PollIntervalMs = 15;
    public const int HoldMs = 1500;
    const int ChannelCount = 12;

    readonly IDcpTransport _io;
    ProfileArchive? _profile;

    // ---- device-facing model ----
    readonly byte[,] _volume = new byte[2, ChannelCount];            // [mix, channel]; mix 1 = submix
    readonly ushort[,] _routeBase = new ushort[Ids.RoutingRows, Ids.RoutingCols]; // routing before mutes
    readonly ushort[,] _routeSent = new ushort[Ids.RoutingRows, Ids.RoutingCols];
    readonly uint[] _colours = new uint[130];
    readonly byte[] _buttons = new byte[24];
    readonly Channel[] _faders = { Channel.Mic, Channel.Chat, Channel.Music, Channel.System };
    readonly (byte, byte)[] _faderDisplay = new (byte, byte)[4];
    readonly sbyte[] _encoderPos = new sbyte[4];
    readonly Dictionary<uint, int> _effectSent = new();

    // ---- app-side state (mirrors the profile) ----
    readonly int[] _muteState = new int[5];          // faders 0..3, cough 4: 0 unmuted, 1 muted-to-target, 2 muted-all
    readonly int[] _muteFunction = new int[5];
    readonly byte[] _preMuteLevel = new byte[5];
    readonly bool[] _muteZeroed = new bool[4];
    readonly byte[] _animMods = new byte[3];
    int _fullSends;
    bool _coughToggle = true;
    bool _fxOn, _megaphoneOn, _robotOn, _hardtuneOn, _bleepHeld;
    int _effectBank;          // 0..5
    int _sampleBank;          // 0..2
    readonly int[] _knob = new int[4];               // pitch, gender, reverb, echo (profile knob units)
    int _pitchRange = 24, _genderRange = 25;
    string _hardtuneSource = "ALL";

    // ---- input tracking ----
    uint _lastMask;
    readonly byte[] _lastEncoders = new byte[4];
    readonly byte[] _lastFaders = new byte[4];
    bool _haveInput;
    readonly Dictionary<int, DateTime> _holdStart = new();   // button bit -> press time
    readonly HashSet<int> _holdFired = new();
    int _armedSaveBank = -1;
    bool _sampleClearArmed;

    public string FirmwareText { get; private set; } = "unknown";
    public event Action<ButtonEvent>? ButtonEvent;
    public ISamplerHost? Sampler { get; set; }

    /// <summary>BLOCK_* polarity: true means value 1 = effect block enabled. Unverified; see docs/TESTING.md.</summary>
    public static bool BlockOneMeansEnabled { get; set; } = true;

    public GoXlrController(IDcpTransport io) => _io = io;

    /// <summary>
    /// GoXLR Mini (USB id 0x8FE4). The official app sends it the same commands as the full-size
    /// unit; the Mini has no fader screens, encoders, effects buttons or sampler, so the screens and
    /// encoder rings are not sent to it, and effect parameters it refuses are not treated as errors.
    /// </summary>
    public bool IsMini => _io.Identity?.IsMini == true;

    // ===================================================================== init

    public void Initialize()
    {
        foreach (var step in DeviceInit.Sequence)
        {
            try
            {
                var reply = _io.Transact(step.Cmd, step.Sub, step.Payload, step.MaxReply);
                step.OnReply?.Invoke(this, reply);
            }
            catch (DcpException ex) when (ex.Kind == DcpError.DeviceError && step.Optional)
            {
                // Some queries are firmware-version dependent; keep going like the official app does.
            }
        }
        ReadInputs(force: true);
    }

    internal void SetFirmware(string text) => FirmwareText = text;

    // ===================================================================== scribble screens

    readonly byte[]?[] _scribbles = new byte[4][];

    /// <summary>
    /// Sets one fader screen: 128x64, 1 bit per pixel, 8 pages of 128 columns, bit n = row n of the
    /// page, 0 = dark pixel (layout confirmed from the official app's 0x802 traffic).
    /// </summary>
    public void SetScribble(int fader, byte[] bitmap)
    {
        if (fader is < 0 or > 3 || bitmap.Length != ScribbleBytes) throw new ArgumentException("bad scribble");
        _scribbles[fader] = bitmap;
        if (!IsMini) _io.Transact(Cmd.Scribble, (ushort)fader, bitmap);
    }

    public const int ScribbleBytes = 1024;
    public byte[]? GetScribble(int fader) => _scribbles[fader];

    /// <summary>Mic input meter (cmd 0x80c, u16 reply), as the official mic page polls it.</summary>
    public int ReadMicLevel()
    {
        var r = _io.Transact(0x80c, 0, ReadOnlySpan<byte>.Empty, 2);
        return r.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(r) : -1;
    }

    // ===================================================================== profile -> device

    public void ApplyProfile(ProfileArchive p)
    {
        _profile = p;
        LoadModelFromProfile(p);
        SendAll();
    }

    void LoadModelFromProfile(ProfileArchive p)
    {
        // Volumes (main mix and submix).
        foreach (var (stem, ch) in Ids.LevelAttrs)
        {
            _volume[0, (int)ch] = (byte)Math.Clamp(p.GetInt("mixerTree", stem + "Level", 127), 0, 255);
            if (p.Get("submixerTree", stem + "Level") is { } sub)
                _volume[1, (int)ch] = (byte)Math.Clamp(Encodings.ParseInt(sub, 127), 0, 255);
        }

        // Routing.
        Array.Clear(_routeBase);
        foreach (var input in Ids.RoutingInputs)
            foreach (var output in Ids.RoutingOutputs)
            {
                var v = (ushort)Math.Clamp(Encodings.ParseInt(p.Get("mixerTree", input.Stem + "To" + output.Stem)), 0, 0xFFFF);
                _routeBase[input.Row, output.Col] = v;
                _routeBase[input.Row + 1, output.Col + 1] = v;
            }

        // Faders.
        for (int i = 0; i < 4; i++)
        {
            int idx = p.GetInt("FaderMeter" + i, $"FaderMeter{i}listIndex", i);
            _faders[i] = Ids.FaderListIndexToChannel[Math.Clamp(idx, 0, Ids.FaderListIndexToChannel.Length - 1)];
            _faderDisplay[i] = Encodings.FaderDisplay(p.Get("FaderMeter" + i, $"FaderMeter{i}Display"));
        }

        // Mutes.
        for (int i = 0; i < 4; i++)
        {
            var el = "mute" + (i + 1);
            _muteFunction[i] = MuteFunctionIndex(p.Get(el, el + "Function"));
            _muteState[i] = Math.Clamp(p.GetInt(el, el + "state"), 0, 2);
            _preMuteLevel[i] = (byte)Math.Clamp(p.GetInt(el, el + "prevLevel", 255), 0, 255);
            // A profile saved while muted-to-all already has the channel at 0 and the level in prevLevel.
            _muteZeroed[i] = _muteState[i] == 2 || (_muteState[i] == 1 && _muteFunction[i] == 0);
        }
        _muteFunction[4] = Math.Clamp(p.GetInt("muteChat", "coughButtonMuteSourceSelection"), 0, 4);
        // 1 = toggle (tap/hold like a fader mute), 0 = mute only while held.
        _coughToggle = p.GetInt("muteChat", "coughButtonToggleSetting") == 1;
        _muteState[4] = Math.Clamp(p.GetInt("muteChat", "muteChatstate"), 0, 2);

        // Effects.
        _effectBank = Math.Max(0, Array.IndexOf(Ids.EffectBanks, p.Get("selectedContext", "selectedEffectBank") ?? "effects1"));
        for (int i = 0; i < 6; i++)
            if (p.GetInt(Ids.EffectBanks[i], Ids.EffectBanks[i] + "state") == 1) { _effectBank = i; break; }
        _fxOn = p.GetInt("fxClear", "fxClearstate") == 1;
        _megaphoneOn = p.GetInt("megaphoneEffect", "megaphoneEffectstate") == 1;
        _robotOn = p.GetInt("robotEffect", "robotEffectstate") == 1;
        _hardtuneOn = p.GetInt("hardtuneEffect", "hardtuneEffectstate") == 1;
        _sampleBank = Math.Max(0, Array.IndexOf(new[] { "sampleStackA", "sampleStackB", "sampleStackC" },
            p.Get("selectedContext", "selectedSampleStack") ?? "sampleStackA"));

        // Colours.
        LoadColours(p);
    }

    static int MuteFunctionIndex(string? v)
    {
        if (string.IsNullOrEmpty(v)) return 0;
        if (v.Contains("Stream")) return 1;
        if (v.Contains("Chat")) return 2;
        if (v.Contains("Phones")) return 3;
        if (v.Contains("Line Out") || v.Contains("LineOut")) return 4;
        return 0;
    }

    void LoadColours(ProfileArchive p)
    {
        Array.Clear(_colours);
        uint C(string el, int n) => Encodings.Colour(p.Get(el, $"{el}colour{n}"));
        uint Off(string el)
        {
            var style = p.Get(el, el + "offStyle");
            return style is "COLOUR2" or "DIMMEDCOLOUR2" ? C(el, 1) : 0;
        }

        for (int i = 0; i < 4; i++) _colours[2 * i] = C("scribble" + (i + 1), 0);
        _colours[8] = _colours[10] = C("logoX", 0);
        _colours[9] = _colours[11] = Off("logoX");
        for (int i = 0; i < 4; i++)
        {
            var m = "mute" + (i + 1);
            _colours[12 + 2 * i] = C(m, 0);
            _colours[13 + 2 * i] = Off(m);
            var f = "FaderMeter" + i;
            _colours[20 + 14 * i] = C(f, 0);
            _colours[21 + 14 * i] = C(f, 1);
        }
        for (int i = 0; i < 6; i++)
        {
            var e = Ids.EffectBanks[i];
            _colours[77 + 2 * i] = C(e, 0);
            _colours[78 + 2 * i] = Off(e);
        }
        for (int i = 0; i < 4; i++)
        {
            var e = Ids.Encoders[i];
            _colours[89 + 3 * i] = C(e, 1);
            _colours[90 + 3 * i] = C(e, 0);
            _colours[91 + 3 * i] = C(e, 2);
        }
        for (int i = 0; i < 3; i++)
        {
            var b = Ids.SampleBanks[i];
            _colours[102 + 2 * i] = C(b, 0);
            _colours[103 + 2 * i] = Off(b);
        }
        var pads = new[] { "sampleClear", "sampleTopLeft", "sampleTopRight", "sampleBottomLeft", "sampleBottomRight" };
        for (int i = 0; i < pads.Length; i++)
        {
            _colours[108 + 2 * i] = C(pads[i], 0);
            _colours[109 + 2 * i] = i == 0 ? 0 : Off(pads[i]);
        }
        var fx = new[] { "megaphoneEffect", "robotEffect", "hardtuneEffect", "fxClear" };
        for (int i = 0; i < fx.Length; i++)
        {
            _colours[118 + 2 * i] = C(fx[i], 0);
            _colours[119 + 2 * i] = Off(fx[i]);
        }
        _colours[126] = C("swear", 0);
        _colours[127] = Off("swear");
        _colours[128] = C("muteChat", 0);
        _colours[129] = Off("muteChat");
    }

    void SendAll()
    {
        // Channel mutes for every output channel (mic..lineOut), as the official app does first.
        for (int ch = 0; ch <= (int)Channel.LineOut; ch++)
            _io.Transact(Cmd.ChannelState, (ushort)ch, new[] { (byte)(ChannelMutedAll((Channel)ch) ? 1 : 0) });
        // Main mix: mic..lineOut. Submix: only the eight inputs (mic..music). Bleep is never set.
        for (int ch = 0; ch <= (int)Channel.LineOut; ch++)
            SendVolume(0, (Channel)ch, _volume[0, ch], force: true);
        if (_profile?.Element("submixerTree") != null)
            for (int ch = 0; ch <= (int)Channel.Music; ch++)
                SendVolume(1, (Channel)ch, _volume[1, ch], force: true);
        // On later profile loads the official app copies each fader channel's main level into its
        // submix level (capture: Sleep 05/00/00/00, Default FE/6D/99/82 = those profiles' main levels).
        if (_fullSends > 0 && _profile?.Element("submixerTree") != null)
            for (int i = 0; i < 4; i++)
                if ((int)_faders[i] <= (int)Channel.Music) SendVolume(1, _faders[i], _volume[0, (int)_faders[i]], force: true);

        for (int i = 0; i < 4; i++) SendFaderAssign(i);
        if (!IsMini)
            for (int i = 0; i < 4; i++) if (_scribbles[i] is { } s) _io.Transact(Cmd.Scribble, (ushort)i, s);
        for (int i = 0; i < 4; i++) SendFaderDisplay(i);
        _io.Transact(Cmd.Colours, 0, ColourBytes());
        ApplyEffectBank(_effectBank, force: true);
        ApplyMuteRouting(force: true);
        foreach (var ch in _faders.Distinct())
            _io.Transact(Cmd.ChannelState, (ushort)ch, new[] { (byte)(ChannelMutedAll(ch) ? 1 : 0) });
        ApplyMicMuteParam();
        SendButtonStates();
        SendAnimation();
        SendMonitorAndMixAssign();
    }

    /// <summary>
    /// 0x818 (headphone monitor mix) and 0x817 (per-output mix assignment), sent after routing by the
    /// official app. Values are what GoXLR App 1.6.4 sends with submixes off; their encoding for
    /// submix mode is not decoded yet, so other values are not attempted.
    /// </summary>
    void SendMonitorAndMixAssign()
    {
        _io.Transact(Cmd.MonitorMix, 0, new byte[] { 0 });
        // First byte is 0x0E on the connect-time send and 0x04 after any later profile load (capture).
        byte first = _fullSends++ == 0 ? (byte)0x0E : (byte)0x04;
        _io.Transact(Cmd.MixAssign, 0, new byte[] { first, 0x06, 0x02, 0x08, 0x0E, 0x0E, 0x0E, 0x0E });
    }

    // ===================================================================== senders

    void SendVolume(int mix, Channel ch, byte value, bool force = false)
    {
        if (!force && _volume[mix, (int)ch] == value) return;
        _volume[mix, (int)ch] = value;
        _io.Transact(Cmd.Volume, (ushort)(((mix << 4) | (int)ch) & 0xFF), new[] { value });
    }

    void SendFaderAssign(int fader)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)_faders[fader]);
        _io.Transact(Cmd.FaderAssign, (ushort)fader, buf);
    }

    void SendFaderDisplay(int fader)
    {
        var (g, m) = _faderDisplay[fader];
        _io.Transact(Cmd.FaderDisplay, (ushort)fader, new[] { g, m });
    }

    byte[] ColourBytes()
    {
        var buf = new byte[_colours.Length * 4];
        for (int i = 0; i < _colours.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i * 4), _colours[i]);
        return buf;
    }

    void SendRoutingRow(int row)
    {
        var buf = new byte[Ids.RoutingCols * 2];
        for (int c = 0; c < Ids.RoutingCols; c++) BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(c * 2), _routeSent[row, c]);
        _io.Transact(Cmd.RoutingRow, (ushort)row, buf);
    }

    void SendEffects(IEnumerable<(uint Key, int Value)> items, bool force = false)
    {
        var list = new List<(uint, int)>();
        foreach (var (k, v) in items)
        {
            if (!force && _effectSent.TryGetValue(k, out var old) && old == v) continue;
            _effectSent[k] = v;
            list.Add((k, v));
        }
        // Keep packets modest; the official app sends whole queues but chunking is equivalent.
        for (int start = 0; start < list.Count; start += 64)
        {
            var chunk = list.Skip(start).Take(64).ToArray();
            var buf = new byte[chunk.Length * 8];
            for (int i = 0; i < chunk.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i * 8), chunk[i].Item1);
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(i * 8 + 4), chunk[i].Item2);
            }
            try { _io.Transact(Cmd.EffectParams, 0, buf); }
            catch (DcpException ex) when (IsMini && ex.Kind == DcpError.DeviceError) { }
        }
    }

    void SendEffect(string name, int value)
    {
        if (EffectKeys.ByName.TryGetValue(name, out var key)) SendEffects(new[] { (key, value) });
    }

    void SendMicParams(IEnumerable<(uint Key, uint Value)> items)
    {
        var arr = items.ToArray();
        if (arr.Length == 0) return;
        var buf = new byte[arr.Length * 8];
        for (int i = 0; i < arr.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i * 8), arr[i].Key);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(i * 8 + 4), arr[i].Value);
        }
        _io.Transact(Cmd.MicParams, 0, buf);
    }

    void SendButtonStates()
    {
        RecomputeButtonStates();
        _io.Transact(Cmd.ButtonStates, 0, _buttons);
    }

    void SendAnimation()
    {
        if (_profile == null) return;
        int mode = _profile.GetInt("animationTree", "animationMode", 5);
        // The Mini has no Ripple animation: the official app turns mode 4 into 5 (off) for PID 0x8FE4.
        if (IsMini && mode == 4) mode = 5;
        // Bytes 2..4 are mod1, mod2, mod3 by name. A profile without them keeps the previous
        // profile's values, as the official app does (capture: Sleep -> Default kept 00 64 01).
        for (int i = 0; i < 3; i++)
            if (_profile.Get("animationTree", "mod" + (i + 1)) is { } v)
                _animMods[i] = (byte)Math.Clamp((int)Math.Truncate(double.Parse(v, CultureInfo.InvariantCulture)), 0, 255);
        _io.Transact(Cmd.Animation, 0, new byte[] { (byte)(mode == 5 ? 0 : 1), (byte)mode, _animMods[0], _animMods[1], _animMods[2] });
    }

    // ===================================================================== effects

    XElement? BankPreset(string tree, int bank) => _profile?.Element(tree)?.Element($"{tree}preset{bank + 1}");

    void ApplyEffectBank(int bank, bool force = false)
    {
        _effectBank = bank;
        var items = new List<(uint, int)>();
        foreach (var tree in EffectPreset.EffectTrees)
        {
            var preset = BankPreset(tree, bank);
            if (preset == null) continue;
            foreach (var a in preset.Attributes())
            {
                var name = a.Name.LocalName;
                if (!EffectKeys.PassThroughPrefixes.Any(name.StartsWith)) continue;
                // With tempo sync on (DELAY_SOURCE 1) the official app sends no delay times (capture).
                if (name.StartsWith("DELAY_TIME", StringComparison.Ordinal) && preset.Attribute("DELAY_SOURCE")?.Value == "1") continue;
                if (EffectKeys.ByName.TryGetValue(name, out var key)) items.Add((key, Encodings.ParseInt(a.Value)));
            }
        }

        // Encoders: knob positions and ranges come from the bank's presets.
        _knob[0] = Encodings.ParseInt(BankPreset("pitchEncoder", bank)?.Attribute("PITCH_KNOB_POSITION")?.Value);
        _knob[1] = Encodings.ParseInt(BankPreset("genderEncoder", bank)?.Attribute("GENDER_KNOB_POSITION")?.Value);
        _knob[2] = Encodings.ParseInt(BankPreset("reverbEncoder", bank)?.Attribute("REVERB_KNOB_POSITION")?.Value);
        _knob[3] = Encodings.ParseInt(BankPreset("echoEncoder", bank)?.Attribute("DELAY_KNOB_POSITION")?.Value);
        _pitchRange = Encodings.ParseInt(BankPreset("pitchEncoder", bank)?.Attribute("PITCH_RANGE")?.Value, 24);
        _genderRange = Encodings.ParseInt(BankPreset("genderEncoder", bank)?.Attribute("GENDER_RANGE")?.Value, 25);
        _hardtuneSource = BankPreset("hardtuneEffect", bank)?.Attribute("HARDTUNE_SOURCE")?.Value
                          ?? _profile?.Get("hardtuneEffect", "HARDTUNE_SOURCE") ?? "ALL";

        // Per-bank on/off states for the three FX buttons live in the presets.
        if (BankPreset("megaphoneEffect", bank)?.Attribute("megaphoneEffectstate") is { } ms) _megaphoneOn = ms.Value == "1";
        if (BankPreset("robotEffect", bank)?.Attribute("robotEffectstate") is { } rs) _robotOn = rs.Value == "1";
        if (BankPreset("hardtuneEffect", bank)?.Attribute("hardtuneEffectstate") is { } hs) _hardtuneOn = hs.Value == "1";

        items.AddRange(KnobParams());
        items.AddRange(BlockParams());
        SendEffects(items, force);
        SendEncoders();
        // The official app applies the HardTune source routing only when a profile is sent, not on a
        // bank switch (capture 2026-12-09); during that full send SendAll flushes routing afterwards.
        if (force) ApplyHardtuneSource(sendRouting: false);
    }

    IEnumerable<(uint, int)> KnobParams()
    {
        yield return (EffectKeys.ByName["PITCH_SHIFT"], Encodings.KnobToAmount(_knob[0], _pitchRange));
        yield return (EffectKeys.ByName["GENDER_AMOUNT"], Encodings.KnobToAmount(_knob[1], _genderRange));
        yield return (EffectKeys.ByName["REVERB_OUT_LEVEL"], Encodings.KnobToOutLevel(_knob[2]));
        yield return (EffectKeys.ByName["DELAY_OUT_LEVEL"], Encodings.KnobToOutLevel(_knob[3]));
    }

    IEnumerable<(uint, int)> BlockParams()
    {
        int V(bool on) => (on == BlockOneMeansEnabled) ? 1 : 0;
        yield return (EffectKeys.ByName["BLOCK_REVERB"], V(_fxOn));
        yield return (EffectKeys.ByName["BLOCK_DELAY"], V(_fxOn));
        yield return (EffectKeys.ByName["BLOCK_PITCH"], V(_fxOn));
        yield return (EffectKeys.ByName["BLOCK_GENDER"], V(_fxOn));
        yield return (EffectKeys.ByName["BLOCK_MEGAPHONE"], V(_fxOn && _megaphoneOn));
        yield return (EffectKeys.ByName["BLOCK_ROBOT"], V(_fxOn && _robotOn));
        yield return (EffectKeys.ByName["BLOCK_HARDTUNE"], V(_fxOn && _hardtuneOn));
    }

    void SendEncoders()
    {
        if (IsMini) return;
        for (int i = 0; i < 4; i++)
        {
            int detent = _knob[i];
            if (i == 0 && _hardtuneOn && _fxOn) detent /= 12;
            _encoderPos[i] = (sbyte)Math.Clamp(detent, -128, 127);
            _io.Transact(Cmd.EncoderPosition, (ushort)i, new[] { (byte)_encoderPos[i] });
            byte[] mode = i switch
            {
                0 when _hardtuneOn && _fxOn => new byte[] { 3, (byte)(_pitchRange == 12 ? 1 : 2) },
                0 or 1 => new byte[] { 1, 4 },
                _ => new byte[] { 0, 2 },
            };
            _io.Transact(Cmd.EncoderMode, (ushort)i, mode);
        }
    }

    void ApplyHardtuneSource(bool sendRouting = true)
    {
        foreach (var (stem, _, row) in Ids.RoutingInputs)
        {
            ushort v = 0;
            if (_hardtuneSource == "ALL" && stem is "music" or "game" or "lineIn" or "system") v = 0x400;
            else if (string.Equals(_hardtuneSource, stem, StringComparison.OrdinalIgnoreCase)) v = 0x1000;
            _routeBase[row, Ids.HardTuneSourceCol] = v;
            _routeBase[row + 1, Ids.HardTuneSourceCol] = v;
        }
        if (sendRouting) ApplyMuteRouting();
    }

    // ===================================================================== mutes

    /// <summary>Recomputes the routing that goes to the device: base routing minus "mute to X" cells.</summary>
    void ApplyMuteRouting(bool force = false)
    {
        var desired = (ushort[,])_routeBase.Clone();
        for (int m = 0; m < 5; m++)
        {
            if (_muteState[m] != 1) continue;
            int fn = _muteFunction[m];
            if (fn == 0) continue;
            var ch = m < 4 ? _faders[m] : Channel.Mic;
            var input = Ids.RoutingInputs.FirstOrDefault(r => ChannelOfStem(r.Stem) == ch);
            if (input.Stem == null) continue;
            int col = Ids.MuteFunctionCol[fn];
            desired[input.Row, col] = 0;
            desired[input.Row + 1, col + 1] = 0;
        }
        for (int r = 0; r < Ids.RoutingRows; r++)
        {
            bool changed = force;
            for (int c = 0; c < Ids.RoutingCols && !changed; c++) changed = desired[r, c] != _routeSent[r, c];
            if (!changed) continue;
            for (int c = 0; c < Ids.RoutingCols; c++) _routeSent[r, c] = desired[r, c];
            SendRoutingRow(r);
        }
    }

    static Channel? ChannelOfStem(string stem) => Ids.LevelAttrs.FirstOrDefault(l => l.Stem == stem) is { Stem: not null } l ? l.Ch : null;

    bool ChannelMutedAll(Channel ch) => Enumerable.Range(0, 5).Any(m =>
        (m < 4 ? _faders[m] : Channel.Mic) == ch && (_muteState[m] == 2 || (_muteState[m] == 1 && _muteFunction[m] == 0)));

    bool MicMutedAll() =>
        Enumerable.Range(0, 5).Any(m =>
            (m == 4 || _faders[m] == Channel.Mic) && (_muteState[m] == 2 || (_muteState[m] == 1 && _muteFunction[m] == 0)));

    void ApplyMicMuteParam() => SendEffect("MIC_INPUT_MUTE", MicMutedAll() ? 1 : 0);

    /// <summary>Applies mute state m (fader 0..3 or cough 4) to the device.</summary>
    void ApplyMute(int m)
    {
        var ch = m < 4 ? _faders[m] : Channel.Mic;
        if (m < 4) ApplyMuteVolume(m);
        // Full mute uses the per-channel mute command (0x809, 1 = muted), as FUN_00685ca0 does;
        // "mute to X" is done by routing. The mic additionally gets MIC_INPUT_MUTE.
        _io.Transact(Cmd.ChannelState, (ushort)ch, new[] { (byte)(ChannelMutedAll(ch) ? 1 : 0) });
        if (ch == Channel.Mic) ApplyMicMuteParam();
        ApplyMuteRouting();
        SendButtonStates();
    }

    /// <summary>
    /// A fader muted to everything drops its channel volume to 0 and keeps the old level in
    /// muteNprevLevel; unmuting restores it (official FUN_007806d0: +0x2a = +0x28, +0x28 = 0).
    /// This is what makes the fader's lights and on-screen slider go down.
    /// </summary>
    void ApplyMuteVolume(int m)
    {
        var ch = _faders[m];
        bool all = _muteState[m] == 2 || (_muteState[m] == 1 && _muteFunction[m] == 0);
        if (all && !_muteZeroed[m])
        {
            _muteZeroed[m] = true;
            if (_volume[0, (int)ch] != 0) _preMuteLevel[m] = _volume[0, (int)ch];
            SendVolume(0, ch, 0, force: true);
        }
        else if (!all && _muteZeroed[m])
        {
            _muteZeroed[m] = false;
            SendVolume(0, ch, _preMuteLevel[m] == 0 ? (byte)255 : _preMuteLevel[m], force: true);
        }
    }

    // ===================================================================== LEDs

    string? ProfileStr(string el, string attr) => _profile?.Get(el, attr);

    void RecomputeButtonStates()
    {
        byte Off(string el) => Ids.OffStyleByte(ProfileStr(el, el + "offStyle"));
        void Set(string el, bool on, bool blink = false) =>
            _buttons[Ids.ButtonIndex(el)] = on ? (byte)(blink ? 3 : 1) : Off(el);

        for (int i = 0; i < 6; i++)
            Set(Ids.EffectBanks[i], i == _effectBank, blink: i == _armedSaveBank);
        for (int i = 0; i < 3; i++) Set(Ids.SampleBanks[i], i == _sampleBank);
        for (int m = 0; m < 4; m++) Set("mute" + (m + 1), _muteState[m] != 0, blink: _muteState[m] == 2);
        Set("muteChat", _muteState[4] != 0, blink: _muteState[4] == 2);
        Set("fxClear", _fxOn);
        Set("megaphoneEffect", _megaphoneOn);
        Set("robotEffect", _robotOn);
        Set("hardtuneEffect", _hardtuneOn);
        Set("swear", _bleepHeld);
        Set("sampleClear", _sampleClearArmed, blink: _sampleClearArmed);
        for (int i = 0; i < 4; i++)
        {
            var pad = Ids.SamplePads[i];
            var st = Sampler?.PadState(_sampleBank, i) ?? PadState.Empty;
            _buttons[Ids.ButtonIndex(pad)] = st switch
            {
                PadState.Playing => 1,
                PadState.Recording => 3,
                PadState.Loaded => 2,
                _ => 4,
            };
        }
    }
}
