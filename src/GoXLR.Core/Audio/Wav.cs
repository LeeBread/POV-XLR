using System.Buffers.Binary;
using System.Text;

namespace GoXLR.Core.Audio;

/// <summary>Minimal WAV reader/writer: PCM 16/24/32-bit and IEEE float 32-bit, any channel count.
/// Audio is held as interleaved float samples in [-1, 1].</summary>
public sealed class WavData
{
    public int SampleRate { get; init; } = 48000;
    public int Channels { get; init; } = 2;
    public float[] Samples { get; init; } = Array.Empty<float>();
    public int Frames => Channels == 0 ? 0 : Samples.Length / Channels;
    public double Seconds => SampleRate == 0 ? 0 : (double)Frames / SampleRate;

    public static WavData Load(string path) => Parse(File.ReadAllBytes(path));

    public static WavData Parse(byte[] b)
    {
        if (b.Length < 12 || Encoding.ASCII.GetString(b, 0, 4) != "RIFF" || Encoding.ASCII.GetString(b, 8, 4) != "WAVE")
            throw new InvalidDataException("not a WAV file");
        int pos = 12, fmtTag = 0, channels = 0, rate = 0, bits = 0;
        byte[]? data = null;
        while (pos + 8 <= b.Length)
        {
            var id = Encoding.ASCII.GetString(b, pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(pos + 4));
            int body = pos + 8;
            if (size < 0 || body + size > b.Length) size = b.Length - body;
            if (id == "fmt ")
            {
                fmtTag = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(body));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(body + 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(body + 4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(body + 14));
                if (fmtTag == 0xFFFE && size >= 26) fmtTag = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(body + 24));
            }
            else if (id == "data") data = b.AsSpan(body, size).ToArray();
            pos = body + size + (size & 1);
        }
        if (data == null || channels == 0) throw new InvalidDataException("WAV missing fmt or data");
        int bps = bits / 8;
        int n = data.Length / bps;
        var s = new float[n];
        for (int i = 0; i < n; i++)
        {
            int o = i * bps;
            s[i] = (fmtTag, bits) switch
            {
                (3, 32) => BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(o)),
                (_, 16) => BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(o)) / 32768f,
                (_, 24) => ((data[o] | (data[o + 1] << 8) | ((sbyte)data[o + 2] << 16))) / 8388608f,
                (_, 32) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(o)) / 2147483648f,
                (_, 8) => (data[o] - 128) / 128f,
                _ => throw new InvalidDataException($"unsupported WAV format {fmtTag}/{bits}"),
            };
        }
        return new WavData { SampleRate = rate, Channels = channels, Samples = s };
    }

    /// <summary>Writes 24-bit PCM (what the official sampler records: 48 kHz, stereo, 24-bit).</summary>
    public static void Write24(string path, int rate, int channels, ReadOnlySpan<byte> pcm24)
    {
        using var fs = File.Create(path);
        WriteHeader(fs, rate, channels, 24, pcm24.Length);
        fs.Write(pcm24);
    }

    public static void WriteHeader(Stream s, int rate, int channels, int bits, int dataBytes)
    {
        Span<byte> h = stackalloc byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(h);
        BinaryPrimitives.WriteInt32LittleEndian(h[4..], 36 + dataBytes);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(h[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(h[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(h[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(h[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(h[28..], rate * channels * bits / 8);
        BinaryPrimitives.WriteInt16LittleEndian(h[32..], (short)(channels * bits / 8));
        BinaryPrimitives.WriteInt16LittleEndian(h[34..], (short)bits);
        Encoding.ASCII.GetBytes("data").CopyTo(h[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(h[40..], dataBytes);
        s.Write(h);
    }

    /// <summary>Linear resample + channel map to 48 kHz stereo (the GoXLR Sample device format).</summary>
    public WavData To48kStereo()
    {
        if (SampleRate == 48000 && Channels == 2) return this;
        int outFrames = (int)((long)Frames * 48000 / Math.Max(1, SampleRate));
        var o = new float[outFrames * 2];
        double step = (double)SampleRate / 48000;
        for (int f = 0; f < outFrames; f++)
        {
            double src = f * step;
            int i0 = (int)src;
            int i1 = Math.Min(i0 + 1, Frames - 1);
            float t = (float)(src - i0);
            for (int c = 0; c < 2; c++)
            {
                int sc = Math.Min(c, Channels - 1);
                float a = Samples[i0 * Channels + sc], b = Samples[i1 * Channels + sc];
                o[f * 2 + c] = a + (b - a) * t;
            }
        }
        return new WavData { SampleRate = 48000, Channels = 2, Samples = o };
    }
}
