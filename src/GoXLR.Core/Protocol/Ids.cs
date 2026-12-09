namespace GoXLR.Core.Protocol;

// Identifiers recovered from GoXLR App 1.6.4 (see docs/PROTOCOL.md for evidence and confidence).

/// <summary>DCP command numbers (word0 bits 23..12).</summary>
public static class Cmd
{
    public const ushort EffectParams = 0x801;   // n x {u32 key, i32 value}
    public const ushort Scribble = 0x802;       // sub = fader, bitmap
    public const ushort Colours = 0x803;        // 130 x u32 (B,G,R,0)
    public const ushort RoutingRow = 0x804;     // sub = row, 13 x u16
    public const ushort FaderAssign = 0x805;    // sub = fader, 4 bytes
    public const ushort Volume = 0x806;         // sub = (mix<<4)|channel, 1 byte
    public const ushort ButtonStates = 0x808;   // 24 bytes
    public const ushort ChannelState = 0x809;   // sub = channel, 1 byte
    public const ushort EncoderPosition = 0x80a;// sub = encoder, 1 signed byte
    public const ushort MicParams = 0x80b;      // n x {u32 key, u32 value}
    public const ushort FaderDisplay = 0x814;   // sub = fader, 2 bytes [gradient, meter]
    public const ushort EncoderMode = 0x811;    // sub = encoder, 2 bytes
    public const ushort Animation = 0x816;      // 5 bytes
    public const ushort MixAssign = 0x817;      // 8 bytes
    public const ushort MonitorMix = 0x818;     // 1 byte
}

/// <summary>Mixer channel IDs used by 0x806 / 0x805 / 0x809.</summary>
public enum Channel : byte
{
    Mic = 0, LineIn = 1, Console = 2, System = 3, Game = 4, Chat = 5, Sample = 6, Music = 7,
    Headphones = 8, MicMonitor = 9, LineOut = 10, Bleep = 11,
}

public static class Ids
{
    /// <summary>Profile attribute stem -> channel (mixerTree "{stem}Level").</summary>
    public static readonly (string Stem, Channel Ch)[] LevelAttrs =
    {
        ("mic", Channel.Mic), ("lineIn", Channel.LineIn), ("console", Channel.Console), ("system", Channel.System),
        ("game", Channel.Game), ("chat", Channel.Chat), ("sample", Channel.Sample), ("music", Channel.Music),
        ("headphone", Channel.Headphones), ("mic2headphoneSub", Channel.MicMonitor), ("lineOut", Channel.LineOut),
    };

    /// <summary>Routing inputs: profile stem, display name, matrix row base (L; R = +1).</summary>
    public static readonly (string Stem, string Name, int Row)[] RoutingInputs =
    {
        ("mic", "Mic", 2), ("chat", "Chat", 12), ("music", "Music", 14), ("game", "Game", 10),
        ("console", "Console", 6), ("lineIn", "Line In", 4), ("system", "System", 8), ("sample", "Samples", 16),
    };

    /// <summary>Routing outputs: profile stem, display name, matrix column base (L; R = +1).</summary>
    public static readonly (string Stem, string Name, int Col)[] RoutingOutputs =
    {
        ("HP", "Headphones", 0), ("Stream", "Broadcast Stream", 2), ("LineOut", "Line Out", 8),
        ("Chat", "Chat Mic", 4), ("Sampler", "Sampler", 6),
    };

    public const int RoutingRows = 18, RoutingCols = 13;
    public const ushort RouteOn = 0x2000; // unity gain, 2.13 fixed point
    public const int HardTuneSourceCol = 12;

    /// <summary>Fader source list order in the official UI (FaderMeterN listIndex) -> channel.</summary>
    public static readonly Channel[] FaderListIndexToChannel =
    {
        Channel.Mic, Channel.Chat, Channel.Music, Channel.Game, Channel.Console, Channel.LineIn, Channel.System, Channel.Sample, Channel.Headphones,
    };

    public static readonly string[] MuteFunctions = { "All", "ToStream", "ToVoiceChat", "ToPhones", "ToLineOut" };

    /// <summary>Routing column muted by each mute function (index 1..4).</summary>
    public static readonly int[] MuteFunctionCol = { -1, 2, 4, 0, 8 };

    /// <summary>Button index (byte offset in the 0x808 block) -> profile element name.</summary>
    public static readonly string[] Buttons =
    {
        "effects1", "effects5", "sampleBankA", "sampleTopLeft", "mute1", "effects2", "effects6", "sampleBankB",
        "sampleTopRight", "mute2", "effects3", "robotEffect", "sampleBankC", "sampleBottomRight", "mute3", "effects4",
        "hardtuneEffect", "sampleBottomLeft", "sampleClear", "mute4", "megaphoneEffect", "fxClear", "swear", "muteChat",
    };

    public static int ButtonIndex(string element) => Array.IndexOf(Buttons, element);

    /// <summary>offStyle -> button byte when the button is off.</summary>
    public static byte OffStyleByte(string? offStyle) => offStyle switch
    {
        "DIMMED" => 2,
        "DIMMEDCOLOUR2" => 4,
        _ => 0, // OFF, COLOUR2
    };

    public static readonly string[] FaderDisplays = { "TWO COLOR", "GRADIENT", "METER", "GRADIENT_METER" };

    public static readonly string[] Encoders = { "pitchEncoder", "genderEncoder", "reverbEncoder", "echoEncoder" };
    public static readonly string[] EffectBanks = { "effects1", "effects2", "effects3", "effects4", "effects5", "effects6" };
    public static readonly string[] SampleBanks = { "sampleBankA", "sampleBankB", "sampleBankC" };
    public static readonly string[] SamplePads = { "sampleTopLeft", "sampleTopRight", "sampleBottomLeft", "sampleBottomRight" };
}

/// <summary>Effect / mic-DSP parameter keys for 0x801.</summary>
public static class EffectKeys
{
    public static readonly Dictionary<string, uint> ByName = new(StringComparer.Ordinal)
    {
        ["REVERB_OUT_LEVEL"] = 0x76, ["REVERB_TYPE"] = 0x2e, ["REVERB_DECAY"] = 0x2f, ["REVERB_PREDELAY"] = 0x30,
        ["REVERB_DIFFUSE"] = 0x31, ["REVERB_LOCOLOR"] = 0x32, ["REVERB_HICOLOR"] = 0x33, ["REVERB_HIFACTOR"] = 0x34,
        ["REVERB_MODSPEED"] = 0x35, ["REVERB_MODDEPTH"] = 0x36, ["REVERB_EARLYLEVEL"] = 0x37,
        // The official app's table spells this REVERB_TAILEVEL, so profiles' REVERB_TAILLEVEL is never sent.
        // Kept identical for now (1:1); sending it is a possible later improvement.
        // We send it, which is the evident intent (fixes the original bug).
        ["REVERB_TAILEVEL"] = 0x38, ["REVERB_DRYLEVEL"] = 0x39,
        ["DELAY_OUT_LEVEL"] = 0x75, ["DELAY_SOURCE"] = 0x1e, ["DELAY_TEMPO"] = 0x1f, ["DELAY_DIV_L"] = 0x20,
        ["DELAY_DIV_R"] = 0x21, ["DELAY_TIME_L"] = 0x22, ["DELAY_TIME_R"] = 0x23, ["DELAY_FB_L"] = 0x24,
        ["DELAY_FB_R"] = 0x25, ["DELAY_XFB_L_R"] = 0x26, ["DELAY_XFB_R_L"] = 0x27, ["DELAY_FB_CONTROL"] = 0x28,
        ["DELAY_FILTER_STYLE"] = 0x2a,
        ["PITCH_SHIFT"] = 0x5d, ["PITCH_SHIFT_THRESHOLD"] = 0x159, ["PITCH_SHIFT_INST_RATIO"] = 0x167, ["GENDER_AMOUNT"] = 0x60,
        ["MEGAPHONE_STYLE"] = 0x3a, ["TRANS_DIST_AMT"] = 0x3c, ["TRANS_HP"] = 0x3d, ["TRANS_LP"] = 0x3e,
        ["TRANS_PREGAIN"] = 0x3f, ["TRANS_POSTGAIN"] = 0x40, ["TRANS_DIST_TYPE"] = 0x41, ["TRANS_PRESENCE_GAIN"] = 0x42,
        ["TRANS_PRESENCE_FC"] = 0x43, ["TRANS_PRESENCE_BW"] = 0x44, ["TRANS_BEATBOX_ENABLE"] = 0x45,
        ["TRANS_FILTER_CONTROL"] = 0x46, ["TRANS_FILTER"] = 0x47, ["TRANS_DRIVE_POT_GAIN_COMP_MID"] = 0x48,
        ["TRANS_DRIVE_POT_GAIN_COMP_MAX"] = 0x49,
        ["HARDTUNE_KEYSOURCE"] = 0x59, ["HARDTUNE_AMOUNT"] = 0x5a, ["HARDTUNE_WINDOW"] = 0x5b, ["HARDTUNE_RATE"] = 0x5c,
        ["HARDTUNE_SCALE"] = 0x5e, ["HARDTUNE_PITCH_AMT"] = 0x5f,
        ["ROBOT_DRY_MIX"] = 0x14d, ["ROBOT_SYNTHOSC_PULSEWIDTH"] = 0x146, ["ROBOT_SYNTHOSC_WAVEFORM"] = 0x147,
        ["ROBOT_SYNTHOSC_PITCHBEND"] = 0x148, ["ROBOT_SYNTHOSC_DETUNE"] = 0x149, ["ROBOT_SYNTHOSC_GAIN"] = 0x14a,
        ["ROBOT_SYNTHOSC_LEADMIX"] = 0x153, ["ROBOT_SYNTHOSC_CARRIERMIX"] = 0x154, ["ROBOT_SYNTHOSC_RESOLUTION"] = 0x155,
        ["ROBOT_SYNTHOSC_ESSLEVEL"] = 0x156,
        ["ROBOT_VOCODER_LOW_FREQ"] = 0x133, ["ROBOT_VOCODER_LOW_GAIN"] = 0x134, ["ROBOT_VOCODER_LOW_BW"] = 0x135,
        ["ROBOT_VOCODER_MID_FREQ"] = 0x139, ["ROBOT_VOCODER_MID_GAIN"] = 0x13a, ["ROBOT_VOCODER_MID_BW"] = 0x13b,
        ["ROBOT_VOCODER_HIGH_FREQ"] = 0x136, ["ROBOT_VOCODER_HIGH_GAIN"] = 0x137, ["ROBOT_VOCODER_HIGH_BW"] = 0x138,
        ["ROBOT_VOCODER_GATE_THRESHOLD"] = 0x157,
        ["BLOCK_HARDTUNE"] = 0xd8, ["BLOCK_DELAY"] = 0xd5, ["BLOCK_REVERB"] = 0xd6, ["BLOCK_MEGAPHONE"] = 0xd7,
        ["BLOCK_ROBOT"] = 0x14e, ["BLOCK_GENDER"] = 0x150, ["BLOCK_PITCH"] = 0x151, ["MIC_INPUT_MUTE"] = 0x158,
        ["MIC_EQ_31.5HZ_F"] = 0x126, ["MIC_EQ_31.5HZ_GAIN"] = 0x127, ["MIC_EQ_31.5HZ_BW"] = 0x128,
        ["MIC_EQ_63HZ_F"] = 0xf8, ["MIC_EQ_63HZ_GAIN"] = 0xf9, ["MIC_EQ_63HZ_BW"] = 0xfa,
        ["MIC_EQ_125HZ_F"] = 0x113, ["MIC_EQ_125HZ_GAIN"] = 0x114, ["MIC_EQ_125HZ_BW"] = 0x115,
        ["MIC_EQ_250HZ_F"] = 0x129, ["MIC_EQ_250HZ_GAIN"] = 0x12a, ["MIC_EQ_250HZ_BW"] = 0x12b,
        ["MIC_EQ_500HZ_F"] = 0x116, ["MIC_EQ_500HZ_GAIN"] = 0x117, ["MIC_EQ_500HZ_BW"] = 0x118,
        ["MIC_EQ_1KHZ_F"] = 0x11d, ["MIC_EQ_1KHZ_GAIN"] = 0x11e, ["MIC_EQ_1KHZ_BW"] = 0x11f,
        ["MIC_EQ_2KHZ_F"] = 0x12c, ["MIC_EQ_2KHZ_GAIN"] = 0x12d, ["MIC_EQ_2KHZ_BW"] = 0x12e,
        ["MIC_EQ_4KHZ_F"] = 0x120, ["MIC_EQ_4KHZ_GAIN"] = 0x121, ["MIC_EQ_4KHZ_BW"] = 0x122,
        ["MIC_EQ_8KHZ_F"] = 0x109, ["MIC_EQ_8KHZ_GAIN"] = 0x10a, ["MIC_EQ_8KHZ_BW"] = 0x10b,
        ["MIC_EQ_16KHZ_F"] = 0x12f, ["MIC_EQ_16KHZ_GAIN"] = 0x130, ["MIC_EQ_16KHZ_BW"] = 0x131,
        ["MIC_BASS_F"] = 0xf5, ["MIC_BASS_GAIN"] = 0xf6, ["MIC_TREBLE_F"] = 0x10c, ["MIC_TREBLE_GAIN"] = 0x10d,
        ["MIC_COMP_SELECT"] = 0x14b, ["MIC_DYN_COMP_AMOUNT"] = 0x2, ["MIC_COMP_THRESHOLD"] = 0x13d,
        ["MIC_COMP_RATIO"] = 0x13c, ["MIC_COMP_ATTACK"] = 0x13e, ["MIC_COMP_RELEASE"] = 0x13f,
        ["MIC_COMP_MAKEUPGAIN"] = 0x140, ["MIC_GATE_AMOUNT"] = 0x14f, ["MIC_GATE_THRESOLD"] = 0x11,
        ["MIC_GATE_MODE"] = 0x10, ["MIC_GATE_ATTACK"] = 0x16, ["MIC_GATE_RELEASE"] = 0x17, ["MIC_GATE_ENABLE"] = 0x14,
        ["MIC_GATE_ATTEN"] = 0x15, ["MIC_DEESS_AMOUNT"] = 0xb, ["BLEEP_LEVEL"] = 0x73, ["MIC_SUBMIX_BOOL"] = 0x161,
    };

    /// <summary>Prefixes of effect-tree attributes forwarded to the device as-is (integer).</summary>
    public static readonly string[] PassThroughPrefixes =
        { "REVERB_", "DELAY_", "PITCH_", "GENDER_", "TRANS_", "MEGAPHONE_", "ROBOT_", "HARDTUNE_" };
}

/// <summary>Mic setup keys for 0x80b (full-size).</summary>
public static class MicKeys
{
    public const uint MicType = 0, GainDynamic = 1, GainCondenser = 2, GainTrs = 3;
}
