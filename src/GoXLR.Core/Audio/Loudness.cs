namespace GoXLR.Core.Audio;

/// <summary>
/// ITU-R BS.1770-4 / EBU R128 integrated loudness (K-weighting, 400 ms blocks with 75 % overlap,
/// absolute -70 LUFS and relative -10 LU gates). Used to normalise samples to -23 LUFS, which is
/// what the official app does with TCLoudnessProc.dll.
/// </summary>
public static class Loudness
{
    public const double TargetLufs = -23.0;

    public static double IntegratedLufs(WavData wav)
    {
        var w = wav.To48kStereo();
        int frames = w.Frames;
        if (frames < 48000 * 4 / 10) return double.NegativeInfinity;

        // K-weighting at 48 kHz: high-shelf pre-filter then RLB high-pass (coefficients from BS.1770).
        var pre = new Biquad(1.53512485958697, -2.69169618940638, 1.19839281085285, -1.69065929318241, 0.73248077421585);
        var rlb = new Biquad(1.0, -2.0, 1.0, -1.99004745483398, 0.99007225036621);
        var pre2 = pre.Clone();
        var rlb2 = rlb.Clone();

        var sq = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            double l = rlb.Process(pre.Process(w.Samples[f * 2]));
            double r = rlb2.Process(pre2.Process(w.Samples[f * 2 + 1]));
            sq[f] = l * l + r * r;
        }

        const int block = 19200, hop = 4800; // 400 ms, 100 ms
        var blocks = new List<double>();
        double running = 0;
        for (int f = 0; f < block && f < frames; f++) running += sq[f];
        for (int start = 0; start + block <= frames; start += hop)
        {
            if (start > 0)
            {
                for (int f = start - hop; f < start; f++) running -= sq[f];
                for (int f = start + block - hop; f < start + block; f++) running += sq[f];
            }
            blocks.Add(running / block);
        }

        static double Lufs(double ms) => -0.691 + 10 * Math.Log10(Math.Max(ms, 1e-12));
        var abs = blocks.Where(m => Lufs(m) > -70).ToList();
        if (abs.Count == 0) return double.NegativeInfinity;
        double rel = Lufs(abs.Average()) - 10;
        var gated = abs.Where(m => Lufs(m) > rel).ToList();
        return gated.Count == 0 ? double.NegativeInfinity : Lufs(gated.Average());
    }

    /// <summary>Linear gain that brings the file to -23 LUFS (1.0 when it cannot be measured).</summary>
    public static float NormalizedGain(WavData wav)
    {
        var l = IntegratedLufs(wav);
        if (double.IsInfinity(l) || double.IsNaN(l)) return 1f;
        return (float)Math.Pow(10, (TargetLufs - l) / 20.0);
    }

    sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        double _z1, _z2;
        public double Process(double x)
        {
            double y = b0 * x + _z1;
            _z1 = b1 * x - a1 * y + _z2;
            _z2 = b2 * x - a2 * y;
            return y;
        }
        public Biquad Clone() => new(b0, b1, b2, a1, a2);
    }
}
