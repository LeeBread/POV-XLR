using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using GoXLR.Core;
using GoXLR.Core.Audio;
using GoXLR.Core.Profiles;
using GoXLR.Core.Protocol;

namespace GoXLR.Service.Audio;

/// <summary>
/// The sampler, which (like the official app) runs on the PC: it plays tracks into the GoXLR "Sample"
/// playback device and records from the "Sample" capture device while an empty pad is held.
/// Tracks are stored in the profile under each pad's sampleStackA/B/C node.
/// </summary>
public sealed class Sampler : ISamplerHost, IDisposable
{
    public static readonly string[] PlaybackModes = { "Play-Next", "Play-Stop", "Play-Fade", "Stop On Release", "Fade On Release" };
    const double MaxFadeSeconds = 3.0;
    const int MinRecordingBytes = 105;

    readonly Func<ProfileArchive?> _profile;
    readonly string _samplesDir;
    readonly object _lock = new();
    readonly Dictionary<(int Bank, int Pad), Player> _players = new();
    readonly Dictionary<(int Bank, int Pad), int> _nextTrack = new();
    Recorder? _recorder;
    (int Bank, int Pad) _recordingPad = (-1, -1);
    readonly Dictionary<string, WavData> _cache = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public Sampler(Func<ProfileArchive?> profile, string samplesDir)
    {
        _profile = profile;
        _samplesDir = samplesDir;
    }

    public static string StackName(int bank) => "sampleStack" + "ABC"[bank];

    XElement? Stack(int bank, int pad) =>
        _profile()?.Element(Ids.SamplePads[pad])?.Element(StackName(bank));

    public sealed record Track(string File, double Start, double End, double StartFade, double EndFade, float Gain);

    public List<Track> Tracks(int bank, int pad)
    {
        var list = new List<Track>();
        var stack = Stack(bank, pad);
        if (stack == null) return list;
        foreach (var t in stack.Elements().Where(e => e.Name.LocalName.StartsWith("track_")).OrderBy(e => TrackIndex(e.Name.LocalName)))
        {
            var file = (string?)t.Attribute("track") ?? t.Attributes().Select(a => a.Value)
                .FirstOrDefault(v => v.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            if (file == null) continue;
            list.Add(new Track(file, D(t, "StartPosition", 0), D(t, "EndPosition", 100), D(t, "StartFadePosition", 0),
                D(t, "EndFadePosition", 100), (float)D(t, "NormalizedGain", 1)));
        }
        return list;
    }

    static int TrackIndex(string name) => int.TryParse(name.AsSpan(6), out var i) ? i : 0;
    static double D(XElement e, string a, double fallback) =>
        double.TryParse((string?)e.Attribute(a), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public string Mode(int bank, int pad)
    {
        var s = Stack(bank, pad);
        var v = (string?)s?.Attribute("playbackMode") ?? (string?)s?.Attribute(StackName(bank) + "playbackMode");
        return v != null && PlaybackModes.Contains(v) ? v : "Play-Next";
    }

    public string Order(int bank, int pad)
    {
        var s = Stack(bank, pad);
        return (string?)s?.Attribute("playOrder") ?? "Sequential";
    }

    // ------------------------------------------------------------------ ISamplerHost

    public PadState PadState(int bank, int pad)
    {
        lock (_lock)
        {
            if (_recordingPad == (bank, pad)) return GoXLR.Core.PadState.Recording;
            if (_players.TryGetValue((bank, pad), out var p) && p.IsPlaying) return GoXLR.Core.PadState.Playing;
        }
        return Tracks(bank, pad).Count > 0 ? GoXLR.Core.PadState.Loaded : GoXLR.Core.PadState.Empty;
    }

    public bool PadButton(int bank, int pad, bool pressed)
    {
        var tracks = Tracks(bank, pad);
        if (tracks.Count == 0)
        {
            // Empty pad: record while held.
            if (pressed) StartRecording(bank, pad);
            else StopRecording(bank, pad);
            return true;
        }
        var mode = Mode(bank, pad);
        lock (_lock)
        {
            _players.TryGetValue((bank, pad), out var current);
            bool playing = current?.IsPlaying == true;
            if (pressed)
            {
                switch (mode)
                {
                    case "Play-Next":
                        current?.Stop();
                        Play(bank, pad, tracks);
                        break;
                    case "Play-Stop":
                        if (playing) current!.Stop(); else Play(bank, pad, tracks);
                        break;
                    case "Play-Fade":
                        if (playing) current!.FadeOut(MaxFadeSeconds); else Play(bank, pad, tracks);
                        break;
                    default: // Stop/Fade On Release
                        current?.Stop();
                        Play(bank, pad, tracks);
                        break;
                }
            }
            else if (playing)
            {
                if (mode == "Stop On Release") current!.Stop();
                else if (mode == "Fade On Release") current!.FadeOut(MaxFadeSeconds);
            }
        }
        return true;
    }

    public void ClearPad(int bank, int pad)
    {
        lock (_lock)
        {
            if (_players.Remove((bank, pad), out var p)) p.Stop();
        }
        var stack = Stack(bank, pad);
        if (stack == null) return;
        stack.Elements().Where(e => e.Name.LocalName.StartsWith("track_")).Remove();
        stack.SetAttributeValue(StackName(bank) + "stackSize", 0);
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ track management (panel)

    public void AddTrack(int bank, int pad, string file)
    {
        var profile = _profile() ?? throw new InvalidOperationException("no profile loaded");
        var padEl = profile.Element(Ids.SamplePads[pad]) ?? throw new InvalidOperationException("pad missing");
        var stack = padEl.Element(StackName(bank));
        if (stack == null) { stack = new XElement(StackName(bank)); padEl.Add(stack); }
        float gain = 1f;
        try { gain = Loudness.NormalizedGain(Load(file)); }
        catch (Exception ex) { Log.Write("loudness analysis failed: " + ex.Message); }
        int idx = stack.Elements().Count(e => e.Name.LocalName.StartsWith("track_"));
        stack.Add(new XElement("track_" + idx,
            new XAttribute("track", file),
            new XAttribute("StartPosition", "0"), new XAttribute("EndPosition", "100"),
            new XAttribute("StartFadePosition", "0.004"), new XAttribute("EndFadePosition", "100"),
            new XAttribute("NormalizedGain", gain.ToString(CultureInfo.InvariantCulture))));
        stack.SetAttributeValue(StackName(bank) + "stackSize", idx + 1);
        Changed?.Invoke();
    }

    public void SetMode(int bank, int pad, string mode, string? order)
    {
        var stack = Stack(bank, pad);
        if (stack == null) return;
        if (PlaybackModes.Contains(mode)) stack.SetAttributeValue("playbackMode", mode);
        if (order is "Sequential" or "Random") stack.SetAttributeValue("playOrder", order);
        Changed?.Invoke();
    }

    public void Preview(int bank, int pad)
    {
        var tracks = Tracks(bank, pad);
        if (tracks.Count > 0) lock (_lock) Play(bank, pad, tracks);
    }

    public void StopAll()
    {
        lock (_lock)
        {
            foreach (var p in _players.Values) p.Stop();
            _players.Clear();
        }
    }

    // ------------------------------------------------------------------ playback

    WavData Load(string file)
    {
        var path = ResolvePath(file);
        lock (_cache)
        {
            if (_cache.TryGetValue(path, out var w)) return w;
            w = WavData.Load(path).To48kStereo();
            if (_cache.Count > 32) _cache.Clear();
            _cache[path] = w;
            return w;
        }
    }

    string ResolvePath(string file)
    {
        if (Path.IsPathRooted(file) && File.Exists(file)) return file;
        foreach (var dir in new[] { _samplesDir, Path.Combine(_samplesDir, "Recorded") })
        {
            var p = Path.Combine(dir, Path.GetFileName(file));
            if (File.Exists(p)) return p;
        }
        return file;
    }

    void Play(int bank, int pad, List<Track> tracks)
    {
        int idx;
        if (Order(bank, pad) == "Random") idx = Random.Shared.Next(tracks.Count);
        else
        {
            _nextTrack.TryGetValue((bank, pad), out idx);
            idx %= tracks.Count;
            _nextTrack[(bank, pad)] = (idx + 1) % tracks.Count;
        }
        var t = tracks[idx];
        try
        {
            var wav = Load(t.File);
            var player = new Player(wav, t, () => Changed?.Invoke());
            _players[(bank, pad)] = player;
            player.Start();
        }
        catch (Exception ex) { Log.Write($"sample playback failed ({t.File}): {ex.Message}"); }
        Changed?.Invoke();
    }

    sealed class Player
    {
        readonly WavData _wav;
        readonly int _startFrame, _endFrame, _fadeInEnd;
        int _fadeOutStart, _fadeOutEnd;
        readonly float _gain;
        readonly Action _onFinished;
        volatile bool _stop;
        volatile bool _running;
        int _pos;
        readonly object _fadeLock = new();

        public bool IsPlaying => _running && !_stop;

        public Player(WavData wav, Track t, Action onFinished)
        {
            _wav = wav;
            int frames = wav.Frames;
            int F(double pct) => (int)Math.Clamp(pct / 100.0 * frames, 0, frames);
            _startFrame = F(t.Start);
            _endFrame = Math.Max(_startFrame, F(t.End));
            _fadeInEnd = Math.Max(_startFrame, F(t.StartFade));
            _fadeOutStart = Math.Min(_endFrame, F(t.EndFade));
            _fadeOutEnd = _endFrame;
            _gain = t.Gain <= 0 ? 1f : t.Gain;
            _onFinished = onFinished;
            _pos = _startFrame;
        }

        public void Start()
        {
            _running = true;
            new Thread(Run) { IsBackground = true, Name = "Sample player", Priority = ThreadPriority.AboveNormal }.Start();
        }

        public void Stop() => _stop = true;

        public void FadeOut(double maxSeconds)
        {
            lock (_fadeLock)
            {
                int remaining = _endFrame - _pos;
                int fade = (int)Math.Min(remaining, maxSeconds * 48000);
                _fadeOutStart = _pos;
                _fadeOutEnd = _pos + fade;
            }
        }

        void Run()
        {
            const int framesPerBuffer = 960; // 20 ms
            int device = WinMM.FindOutput("Sample", "Reserved");
            if (device < -1) { Log.Write("GoXLR Sample playback device not found"); _running = false; _onFinished(); return; }
            var fmt = WinMM.WaveFormatEx.Pcm(48000, 2, 16);
            using var ev = new AutoResetEvent(false);
            if (WinMM.waveOutOpen(out var h, device, ref fmt, ev.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMM.CallbackEvent) != 0)
            {
                Log.Write("waveOutOpen failed");
                _running = false;
                _onFinished();
                return;
            }
            var bufs = Enumerable.Range(0, 4).Select(_ => new WaveBuffer(framesPerBuffer * 4)).ToArray();
            int hdrSize = Marshal.SizeOf<WinMM.WaveHdr>();
            var pcm = new short[framesPerBuffer * 2];
            try
            {
                bool finished = false;
                foreach (var b in bufs)
                {
                    if (!Fill(b, pcm, framesPerBuffer)) { finished = true; break; }
                    WinMM.waveOutPrepareHeader(h, b.Header, hdrSize);
                    WinMM.waveOutWrite(h, b.Header, hdrSize);
                }
                while (!finished && !_stop)
                {
                    ev.WaitOne(50);
                    foreach (var b in bufs)
                    {
                        if (!b.Done || _stop) continue;
                        WinMM.waveOutUnprepareHeader(h, b.Header, hdrSize);
                        if (!Fill(b, pcm, framesPerBuffer)) { finished = true; break; }
                        WinMM.waveOutPrepareHeader(h, b.Header, hdrSize);
                        WinMM.waveOutWrite(h, b.Header, hdrSize);
                    }
                }
                // Let queued audio drain unless stopped.
                var until = DateTime.UtcNow.AddMilliseconds(200);
                while (!_stop && DateTime.UtcNow < until && bufs.Any(b => !b.Done)) Thread.Sleep(10);
            }
            finally
            {
                WinMM.waveOutReset(h);
                foreach (var b in bufs) { WinMM.waveOutUnprepareHeader(h, b.Header, hdrSize); b.Dispose(); }
                WinMM.waveOutClose(h);
                _running = false;
                _onFinished();
            }
        }

        bool Fill(WaveBuffer b, short[] pcm, int frames)
        {
            int fadeOutStart, fadeOutEnd;
            lock (_fadeLock) { fadeOutStart = _fadeOutStart; fadeOutEnd = _fadeOutEnd; }
            int end = Math.Min(_endFrame, fadeOutEnd);
            if (_pos >= end) return false;
            int n = Math.Min(frames, end - _pos);
            for (int i = 0; i < n; i++)
            {
                int f = _pos + i;
                float g = _gain;
                if (f < _fadeInEnd && _fadeInEnd > _startFrame) g *= (float)(f - _startFrame) / (_fadeInEnd - _startFrame);
                if (f >= fadeOutStart && fadeOutEnd > fadeOutStart) g *= 1f - (float)(f - fadeOutStart) / (fadeOutEnd - fadeOutStart);
                for (int c = 0; c < 2; c++)
                {
                    float s = Math.Clamp(_wav.Samples[f * 2 + c] * g, -1f, 1f);
                    pcm[i * 2 + c] = (short)(s * 32767);
                }
            }
            _pos += n;
            Marshal.Copy(pcm, 0, b.Data, n * 2);
            b.Reset(n * 4);
            return true;
        }
    }

    // ------------------------------------------------------------------ recording

    void StartRecording(int bank, int pad)
    {
        lock (_lock)
        {
            if (_recorder != null) return;
            var dir = Path.Combine(_samplesDir, "Recorded");
            Directory.CreateDirectory(dir);
            // 24-hour clock (the official app used a 12-hour clock without AM/PM, so names could collide).
            var path = Path.Combine(dir, $"Recording_{DateTime.Now:yyyy-MM-dd'T'HHmmss}.wav");
            try
            {
                _recorder = new Recorder(path);
                _recordingPad = (bank, pad);
            }
            catch (Exception ex) { Log.Write("recording failed to start: " + ex.Message); _recorder = null; }
        }
        Changed?.Invoke();
    }

    void StopRecording(int bank, int pad)
    {
        Recorder? r;
        lock (_lock)
        {
            if (_recordingPad != (bank, pad)) return;
            r = _recorder;
            _recorder = null;
            _recordingPad = (-1, -1);
        }
        if (r == null) return;
        var path = r.Finish();
        if (path != null && new FileInfo(path).Length >= MinRecordingBytes + 44) AddTrack(bank, pad, path);
        else if (path != null) { try { File.Delete(path); } catch { } }
        Changed?.Invoke();
    }

    sealed class Recorder
    {
        readonly string _path;
        readonly IntPtr _h;
        readonly WaveBuffer[] _bufs;
        readonly FileStream _fs;
        readonly Thread _thread;
        readonly AutoResetEvent _ev = new(false);
        readonly int _bits;
        volatile bool _stop;
        int _bytes;

        public Recorder(string path)
        {
            _path = path;
            int device = WinMM.FindInput("Sample", "Reserved");
            if (device < -1) throw new InvalidOperationException("GoXLR Sample recording device not found");
            // The official sampler records 48 kHz / stereo / 24-bit; fall back to 16-bit if refused.
            _bits = 24;
            var fmt = WinMM.WaveFormatEx.Pcm(48000, 2, 24);
            if (WinMM.waveInOpen(out _h, device, ref fmt, _ev.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMM.CallbackEvent) != 0)
            {
                _bits = 16;
                fmt = WinMM.WaveFormatEx.Pcm(48000, 2, 16);
                if (WinMM.waveInOpen(out _h, device, ref fmt, _ev.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, WinMM.CallbackEvent) != 0)
                    throw new InvalidOperationException("waveInOpen failed");
            }
            _fs = File.Create(path);
            WavData.WriteHeader(_fs, 48000, 2, _bits, 0);
            int size = 48000 / 50 * 2 * _bits / 8;
            _bufs = Enumerable.Range(0, 8).Select(_ => new WaveBuffer(size)).ToArray();
            int hdr = Marshal.SizeOf<WinMM.WaveHdr>();
            foreach (var b in _bufs) { WinMM.waveInPrepareHeader(_h, b.Header, hdr); WinMM.waveInAddBuffer(_h, b.Header, hdr); }
            WinMM.waveInStart(_h);
            _thread = new Thread(Run) { IsBackground = true, Name = "Sample recorder" };
            _thread.Start();
        }

        void Run()
        {
            int hdr = Marshal.SizeOf<WinMM.WaveHdr>();
            var tmp = new byte[_bufs[0].Size];
            while (!_stop)
            {
                _ev.WaitOne(50);
                foreach (var b in _bufs)
                {
                    if (!b.Done) continue;
                    var h = b.Read();
                    int n = (int)h.dwBytesRecorded;
                    if (n > 0) { Marshal.Copy(b.Data, tmp, 0, n); _fs.Write(tmp, 0, n); _bytes += n; }
                    if (_stop) break;
                    WinMM.waveInUnprepareHeader(_h, b.Header, hdr);
                    b.Reset(b.Size);
                    WinMM.waveInPrepareHeader(_h, b.Header, hdr);
                    WinMM.waveInAddBuffer(_h, b.Header, hdr);
                }
            }
        }

        public string? Finish()
        {
            _stop = true;
            WinMM.waveInStop(_h);
            _thread.Join(2000);
            WinMM.waveInReset(_h);
            int hdr = Marshal.SizeOf<WinMM.WaveHdr>();
            foreach (var b in _bufs) { WinMM.waveInUnprepareHeader(_h, b.Header, hdr); b.Dispose(); }
            WinMM.waveInClose(_h);
            _fs.Position = 0;
            WavData.WriteHeader(_fs, 48000, 2, _bits, _bytes);
            _fs.Dispose();
            return _path;
        }
    }

    public void Dispose()
    {
        StopAll();
        Recorder? r;
        lock (_lock) { r = _recorder; _recorder = null; }
        r?.Finish();
    }
}
