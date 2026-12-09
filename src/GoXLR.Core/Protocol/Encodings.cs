namespace GoXLR.Core.Protocol;

/// <summary>Value conversions from profile units to device units, as the official app does them.</summary>
public static class Encodings
{
    /// <summary>Full-size EQ frequency: 1/24-octave steps from 20 Hz. 1 kHz -> 135 (matches the device defaults).</summary>
    public static int EqFrequency(double hz) => (int)Math.Round(24.0 * Math.Log2(Math.Max(hz, 1.0) / 20.0), MidpointRounding.ToEven);

    public static double EqFrequencyHz(int code) => 20.0 * Math.Pow(2.0, code / 24.0);

    /// <summary>Gate attenuation percent -> dB (FUN_006774a0 + table @01ec2fb8).</summary>
    public static int GateAttenuation(double percent)
    {
        if (percent > 99) return -61;
        int idx = Math.Clamp((int)(percent * 0.24), 0, 23);
        return idx == 23 ? -30 : -6 - idx;
    }

    /// <summary>Reverb / echo knob (0..24) -> output level dB.</summary>
    public static int KnobToOutLevel(int knob) => knob == 0 ? -36 : (int)Math.Round(knob * 7.0 / 6.0 - 28.0, MidpointRounding.ToEven);

    /// <summary>Pitch / gender knob (signed steps, +-24 = full range) -> amount.</summary>
    public static int KnobToAmount(int knob, int range) => (int)Math.Round(knob * range / 24.0, MidpointRounding.ToEven);

    /// <summary>Mic gain dB -> 16.16 fixed point as stored in mic profiles and sent with 0x80b.</summary>
    public static uint GainToFixed(double db) => (uint)(int)Math.Round(db * 65536.0);
    public static double FixedToGain(long raw) => raw / 65536.0;

    /// <summary>Profile colour "AARRGGBB" hex -> device u32 (alpha dropped).</summary>
    public static uint Colour(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return 0;
        return uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var v) ? v & 0x00FFFFFF : 0;
    }

    /// <summary>Fader display style name -> [gradient, meter].</summary>
    public static (byte Gradient, byte Meter) FaderDisplay(string? name) => name switch
    {
        "GRADIENT" => (1, 0),
        "METER" => (0, 1),
        "GRADIENT_METER" => (1, 1),
        _ => (0, 0),
    };

    public static int ParseInt(string? s, int fallback = 0)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        // The official app uses atoi(): leading integer part, "3.000000" -> 3, "-9.5" -> -9.
        if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return (int)Math.Truncate(d);
        return fallback;
    }
}
