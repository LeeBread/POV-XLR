using System.Buffers.Binary;
using System.Text.Json.Nodes;
using GoXLR.Core;
using GoXLR.Core.Audio;
using GoXLR.Core.Profiles;
using GoXLR.Core.Protocol;
using GoXLR.Core.Transport;

// --replay <official.log> <out.log> <profile.goxlr> <mic.goxlrMicProfile> [fromTime]:
// feeds the hardware input reports (0x800 replies) recorded from the official app into our
// controller with the same timing, and writes our outgoing frames in the capture log format.
if (args.Length >= 5 && args[0] == "--replay")
{
    var frames = new List<(TimeSpan T, byte[] Inputs)>();
    bool lastWasPoll = false;
    foreach (var line in File.ReadLines(args[1]))
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 7) continue;
        if (parts[1] == "OUT")
        {
            var hexOut = parts.Length > 7 ? Convert.FromHexString(parts[7]) : Array.Empty<byte>();
            lastWasPoll = hexOut.Length >= 16 && (BinaryPrimitives.ReadUInt32LittleEndian(hexOut) >> 12) == 0x800;
        }
        else if (parts[1] == "IN" && lastWasPoll && parts.Length > 7)
        {
            var hexIn = Convert.FromHexString(parts[7]);
            if (hexIn.Length >= 28) frames.Add((TimeSpan.Parse(parts[0]), hexIn[16..28]));
            lastWasPoll = false;
        }
    }
    var from = args.Length > 5 ? TimeSpan.Parse(args[5]) : TimeSpan.Zero;
    // Optional "HH:mm:ss.fff=path.goxlr" arguments: load that profile at that moment (panel action).
    var profileLoads = args.Skip(6).Select(a => a.Split('=', 2))
        .Select(p => (T: TimeSpan.Parse(p[0]), Path: p[1])).OrderBy(p => p.T).ToList();
    // A load is also an input "frame" so the clock reaches it even when no buttons were pressed.
    foreach (var pl in profileLoads) frames.Add((pl.T, Array.Empty<byte>()));
    frames.Sort((a, b) => a.T.CompareTo(b.T));
    byte[] current = frames.LastOrDefault(f => f.T < from).Inputs ?? new byte[12];
    var mock = new MockDcpTransport();
    mock.Responder = (cmd, sub, payload) => cmd == 0x800 ? current : MockDevice.Respond(cmd, sub, payload);
    var ctl = new GoXlrController(mock);
    ctl.Initialize();
    ctl.ApplyProfile(ProfileArchive.Load(args[3]));
    ctl.ApplyMicProfile(MicProfile.Load(args[4]));
    ctl.Poll();
    mock.ClearLog();

    using var outLog = new StreamWriter(args[2]);
    var clock = from;
    int written = 0;
    void Flush()
    {
        var log = mock.Log;
        for (; written < log.Count; written++)
        {
            var (cmd, sub, payload) = log[written];
            var frame = Dcp.BuildRequest(cmd, sub, 0, payload);
            outLog.WriteLine($"{clock:hh\\:mm\\:ss\\.fff} OUT req=2 val=0 idx=0 len={frame.Length} st=00000000 {Convert.ToHexString(frame)}");
        }
    }
    foreach (var (t, inputs) in frames.Where(f => f.T >= from))
    {
        // Let hold timers run in real time up to this report, polling like the service does.
        while (clock < t)
        {
            var step = TimeSpan.FromMilliseconds(Math.Min(GoXlrController.PollIntervalMs, (t - clock).TotalMilliseconds));
            Thread.Sleep(step);
            clock += step;
            ctl.Poll();
            Flush();
        }
        if (inputs.Length == 0)
        {
            var load = profileLoads.First(p => p.T == t);
            ctl.ApplyProfile(ProfileArchive.Load(load.Path));
            Flush();
            continue;
        }
        current = inputs;
        ctl.Poll();
        Flush();
    }
    Console.WriteLine($"replayed {frames.Count(f => f.T >= from)} input reports, wrote {written} frames");
    return 0;
}

// --probe: read-only hardware check (reset, firmware, serial, button poll). Changes no mixer settings.
if (args.Contains("--probe"))
{
    var t = UsbDcpTransport.TryOpenFirst(out var err);
    if (t == null) { Console.WriteLine("open failed: " + err); return 1; }
    Console.WriteLine("opened " + t.Identity);
    Console.WriteLine("notifications: " + (t.HasNotifications ? "registered" : "NOT registered"));
    Console.WriteLine("global data: " + (t.GlobalData is { } g ? Convert.ToHexString(g) : "unreadable"));
    foreach (var (cmd, sub, name) in new (ushort, ushort, string)[] { (0, 0, "reset"), (0x80f, 0, "firmware"), (0x80f, 1, "serial"), (0x800, 0, "inputs") })
    {
        try
        {
            var r = t.Transact(cmd, sub, ReadOnlySpan<byte>.Empty);
            Console.WriteLine($"{name}: {r.Length} bytes {Convert.ToHexString(r.AsSpan(0, Math.Min(r.Length, 48)))}");
            if (name == "firmware") Console.WriteLine("  -> " + DeviceInit.FirmwareString(r));
            if (name == "serial") Console.WriteLine("  -> " + DeviceInit.SerialString(r));
        }
        catch (Exception ex) { Console.WriteLine($"{name}: FAILED {ex.Message}"); }
    }
    t.Dispose();
    return 0;
}

// Offline self-tests: no hardware is touched. Profiles are read from the user's GoXLR folder
// (read-only) and saved only to a temp folder.
int failed = 0, passed = 0;
void Check(bool ok, string name, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("  ok   " + name); }
    else { failed++; Console.WriteLine("  FAIL " + name + (detail.Length > 0 ? " -- " + detail : "")); }
}

var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GoXLR");
var tmp = Path.Combine(Path.GetTempPath(), "goxlr-selftest-" + Environment.ProcessId);
Directory.CreateDirectory(tmp);

Console.WriteLine("DCP framing");
{
    var req = Dcp.BuildRequest(0x806, 0x13, 7, new byte[] { 200 });
    Check(req.Length == 17, "request length = header + payload");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(req) == ((0x806u << 12) | 0x13), "word0 packs cmd<<12 | sub");
    Check(BinaryPrimitives.ReadUInt32LittleEndian(req.AsSpan(4)) == ((7u << 16) | 1), "word1 packs seq<<16 | len");
    var reply = Dcp.BuildRequest(0x806, 0x13, 7, new byte[] { 1, 2, 3 });
    Check(Dcp.ParseReply(reply, reply.Length, 0x806, 0x13, 7).SequenceEqual(new byte[] { 1, 2, 3 }), "reply payload parsed");
    bool threw = false;
    try { Dcp.ParseReply(reply, reply.Length, 0x806, 0x13, 8); } catch (DcpException e) { threw = e.Kind == DcpError.SequenceMismatch; }
    Check(threw, "sequence mismatch rejected");
    var bad = (byte[])reply.Clone();
    bad[8] = 5;
    threw = false;
    try { Dcp.ParseReply(bad, bad.Length, 0x806, 0x13, 7); } catch (DcpException e) { threw = e.Kind == DcpError.DeviceError; }
    Check(threw, "device error status surfaced");
    Check(UsbDcpTransport.DeviceMutexName(@"USB\VID_1220&PID_8FE0\S/N") == @"Global\TCAT.Dice.Mutex.USB.VID_1220.PID_8FE0.S.N",
        "device mutex name matches official format");
}

Console.WriteLine("Encodings");
{
    int[] expected = { 16, 40, 63, 87, 111, 135, 159, 183, 207, 231 };
    double[] hz = { 31.5, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
    Check(hz.Select(Encodings.EqFrequency).SequenceEqual(expected), "EQ frequency codes match device defaults",
        string.Join(",", hz.Select(Encodings.EqFrequency)));
    Check(Encodings.GateAttenuation(52) == -18 && Encodings.GateAttenuation(80) == -25 && Encodings.GateAttenuation(100) == -61,
        "gate attenuation table", $"{Encodings.GateAttenuation(52)},{Encodings.GateAttenuation(80)},{Encodings.GateAttenuation(100)}");
    Check(Encodings.KnobToOutLevel(0) == -36 && Encodings.KnobToOutLevel(24) == 0, "reverb/echo knob levels");
    Check(Encodings.KnobToAmount(12, 24) == 12 && Encodings.KnobToAmount(-24, 12) == -12, "pitch/gender amount");
    Check(Encodings.Colour("FF00FFFF") == 0x0000FFFF, "colour drops alpha");
    Check(Encodings.ParseInt("3.00000000000000000000") == 3 && Encodings.ParseInt("-9.5") == -9, "atoi-style parsing");
    Check(Encodings.GainToFixed(41) == 2686976, "mic gain 16.16");
}

Console.WriteLine("Profiles (read-only from " + docs + ")");
var profileFiles = Directory.Exists(Path.Combine(docs, "Profiles")) ? Directory.GetFiles(Path.Combine(docs, "Profiles"), "*.goxlr") : Array.Empty<string>();
Check(profileFiles.Length > 0, "found profiles", profileFiles.Length.ToString());
foreach (var file in profileFiles)
{
    var name = Path.GetFileName(file);
    ProfileArchive p;
    try { p = ProfileArchive.Load(file); }
    catch (Exception ex) { Check(false, "load " + name, ex.Message); continue; }
    Check(p.Element("mixerTree") != null, $"{name}: has mixerTree");

    var mock = new MockDcpTransport { Responder = MockDevice.Respond };
    var ctl = new GoXlrController(mock);
    ctl.Initialize();
    mock.ClearLog();
    ctl.ApplyProfile(p);
    var log = mock.Log;
    Check(log.Count(l => l.Cmd == Cmd.Volume && l.Sub < 0x10) >= 11, $"{name}: main-mix volumes sent");
    Check(log.Any(l => l.Cmd == Cmd.Colours && l.Payload.Length == 520), $"{name}: colour map is 130 x u32");
    Check(log.Count(l => l.Cmd == Cmd.RoutingRow) == 18 && log.Where(l => l.Cmd == Cmd.RoutingRow).All(l => l.Payload.Length == 26),
        $"{name}: 18 routing rows of 13 x u16 (as the official app sends)");
    Check(log.Count(l => l.Cmd == Cmd.FaderAssign) == 4, $"{name}: 4 fader assignments");
    Check(log.Any(l => l.Cmd == Cmd.ButtonStates && l.Payload.Length == 24), $"{name}: 24 button states");
    Check(log.Any(l => l.Cmd == Cmd.EffectParams && l.Payload.Length % 8 == 0 && l.Payload.Length > 0), $"{name}: effect params");
    Check(log.Count(l => l.Cmd == Cmd.EncoderPosition) == 4 && log.Count(l => l.Cmd == Cmd.EncoderMode) == 4, $"{name}: encoders");

    // Routing row content: mic -> stream must match the profile.
    var micToStream = Encodings.ParseInt(p.Get("mixerTree", "micToStream"));
    var micRow = log.Last(l => l.Cmd == Cmd.RoutingRow && l.Sub == 2).Payload;
    Check(BinaryPrimitives.ReadUInt16LittleEndian(micRow.AsSpan(2 * 2)) == micToStream, $"{name}: mic->stream cell matches profile");

    // State JSON builds.
    var json = ctl.StateJson();
    Check(json["faders"] is JsonArray { Count: 4 }, $"{name}: state JSON");

    // Round-trip save keeps everything (to temp only).
    var outPath = Path.Combine(tmp, name);
    ctl.WriteStateToProfile(p);
    p.Save(outPath);
    var back = ProfileArchive.Load(outPath);
    Check(back.Extras.Count == p.Extras.Count && back.Root.Elements().Count() == p.Root.Elements().Count(),
        $"{name}: save round-trip preserves elements and scribbles");
}

Console.WriteLine("Mute behaviour");
if (profileFiles.Length > 0)
{
    var p = ProfileArchive.Load(profileFiles[0]);
    var mock = new MockDcpTransport { Responder = MockDevice.Respond };
    var ctl = new GoXlrController(mock);
    ctl.ApplyProfile(p);
    // Find a fader not holding the mic and give it "mute to stream".
    int f = Enumerable.Range(0, 4).First(i => ((JsonArray)ctl.StateJson()["faders"]!)[i]!["channel"]!.ToString() != "mic");
    var ch = ((JsonArray)ctl.StateJson()["faders"]!)[f]!["channel"]!.ToString();
    var input = Ids.RoutingInputs.First(r => r.Stem == ch);
    ctl.ApplyOp(new JsonObject { ["op"] = "setRoute", ["input"] = ch, ["output"] = "Stream", ["on"] = true }, p);
    ctl.ApplyOp(new JsonObject { ["op"] = "setMuteFunction", ["target"] = f, ["function"] = 1 }, p);
    ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = f, ["state"] = 1 }, p);
    Check(ctl.RoutingSent(input.Row, 2) == 0, "mute-to-stream zeroes the stream cell");
    Check(ctl.RoutingSent(input.Row, 0) == Encodings.ParseInt(p.Get("mixerTree", ch + "ToHP")), "other outputs untouched");
    mock.ClearLog();
    ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = f, ["state"] = 0 }, p);
    Check(ctl.RoutingSent(input.Row, 2) == Ids.RouteOn, "unmute restores the stream cell");
    ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = f, ["state"] = 2 }, p);
    Check(mock.Log.Any(l => l.Cmd == Cmd.ChannelState && l.Payload[0] == 1), "mute-all sends channel mute (0x809)");
    var chId = (int)Enum.Parse<Channel>(ch, true);
    Check(mock.Log.Any(l => l.Cmd == Cmd.Volume && l.Sub == chId && l.Payload[0] == 0), "mute-all drops the channel volume to 0");
    mock.ClearLog();
    ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = f, ["state"] = 0 }, p);
    Check(mock.Log.Any(l => l.Cmd == Cmd.Volume && l.Sub == chId && l.Payload[0] > 0), "unmute restores the channel volume");

    // Cough in hold mode mutes the mic via MIC_INPUT_MUTE.
    ctl.ApplyOp(new JsonObject { ["op"] = "setCoughMode", ["toggle"] = false }, p);
    mock.ClearLog();
    ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = "cough", ["state"] = 1 }, p);
    bool micMuted = mock.Log.Where(l => l.Cmd == Cmd.EffectParams).Any(l =>
        Enumerable.Range(0, l.Payload.Length / 8).Any(i => BinaryPrimitives.ReadUInt32LittleEndian(l.Payload.AsSpan(i * 8)) == 0x158 &&
                                                          BinaryPrimitives.ReadInt32LittleEndian(l.Payload.AsSpan(i * 8 + 4)) == 1));
    Check(micMuted, "cough mute sends MIC_INPUT_MUTE=1");
}

Console.WriteLine("Mute then unmute restores the level (mixer reports its own slide to 0)");
if (profileFiles.Length > 0)
{
    var p = ProfileArchive.Load(profileFiles[0]);
    uint mask = 0;
    byte fader0 = 0;
    var mock = new MockDcpTransport();
    mock.Responder = (cmd, sub, payload) => cmd == 0x800
        ? BitConverter.GetBytes(mask).Concat(new byte[4]).Concat(new[] { fader0, (byte)0, (byte)0, (byte)0 }).ToArray()
        : MockDevice.Respond(cmd, sub, payload);
    var ctl = new GoXlrController(mock);
    ctl.ApplyProfile(p);
    ctl.ApplyOp(new JsonObject { ["op"] = "setMuteFunction", ["target"] = 0, ["function"] = 0 }, p);   // Mute All
    ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = 0, ["state"] = 0 }, p);
    var chName = ((JsonArray)ctl.StateJson()["faders"]!)[0]!["channel"]!.ToString();
    int chId = (int)Enum.Parse<Channel>(chName, true);
    fader0 = 140;
    ctl.Initialize();                       // adopts fader 0 at 140
    ctl.Poll();
    mask = 0; fader0 = 160; ctl.Poll();     // user sets the fader to 160
    mask = 1u << 4; ctl.Poll(); mask = 0; ctl.Poll();   // tap mute (Mute All)
    Check(ctl.MuteState(0) == 1, "fader 1 muted");
    foreach (var v in new byte[] { 120, 60, 10, 0 }) { fader0 = v; ctl.Poll(); }   // mixer slides to 0
    mock.ClearLog();
    mask = 1u << 4; ctl.Poll(); mask = 0; ctl.Poll();   // tap again: unmute
    var restore = mock.Log.LastOrDefault(l => l.Cmd == Cmd.Volume && l.Sub == chId).Payload;
    Check(restore != null && restore[0] == 160, "unmute restores 160, not full volume", restore == null ? "none" : restore[0].ToString());
}

Console.WriteLine("GoXLR Mini");
Check(new DeviceIdentity(0x1220, 0x8FE4, 0, "", "TC-Helicon", "GoXLR", 0).IsMini, "PID 0x8FE4 is a Mini");
Check(!new DeviceIdentity(0x1220, 0x8FE0, 0, "", "TC-Helicon", "GoXLR", 0).IsMini, "PID 0x8FE0 is full-size");
if (profileFiles.Length > 0)
{
    var p = ProfileArchive.Load(profileFiles[0]);
    var inputs = new byte[12];
    var mock = new MockDcpTransport(mini: true);
    mock.Responder = (cmd, sub, payload) => cmd == 0x800 ? inputs : MockDevice.Respond(cmd, sub, payload);
    var ctl = new GoXlrController(mock);
    Check(ctl.IsMini, "controller sees the Mini");
    ctl.Initialize();
    mock.ClearLog();
    ctl.ApplyProfile(p);
    var log = mock.Log;
    Check(!log.Any(l => l.Cmd == Cmd.Scribble), "Mini: no fader-screen images sent");
    Check(!log.Any(l => l.Cmd == Cmd.EncoderPosition || l.Cmd == Cmd.EncoderMode), "Mini: no encoder rings sent");
    Check(log.Count(l => l.Cmd == Cmd.FaderAssign) == 4 && log.Count(l => l.Cmd == Cmd.RoutingRow) == 18
          && log.Any(l => l.Cmd == Cmd.Colours) && log.Any(l => l.Cmd == Cmd.ButtonStates), "Mini: faders, routing, colours and buttons sent");
    ctl.SetScribble(0, new byte[GoXlrController.ScribbleBytes]);
    Check(!mock.Log.Any(l => l.Cmd == Cmd.Scribble), "Mini: a custom screen picture is kept but not sent");

    mock.ClearLog();
    ctl.ApplyOp(new JsonObject { ["op"] = "setAnimation", ["mode"] = 4 }, p);
    var anim = mock.Log.Last(l => l.Cmd == Cmd.Animation).Payload;
    Check(anim[0] == 0 && anim[1] == 5, "Mini: Ripple (mode 4) is sent as off, like the official app", Convert.ToHexString(anim));

    // The Mini reports no encoders; stray bytes there must not turn effect knobs.
    ctl.Poll();
    var before = ctl.StateJson()["effects"]?.ToJsonString();
    inputs[4] = 7; inputs[5] = 0xF9;
    ctl.Poll();
    Check(ctl.StateJson()["effects"]?.ToJsonString() == before, "Mini: encoder bytes are ignored");

    var full = new MockDcpTransport { Responder = MockDevice.Respond };
    var fctl = new GoXlrController(full);
    fctl.ApplyProfile(p);
    full.ClearLog();
    fctl.ApplyOp(new JsonObject { ["op"] = "setAnimation", ["mode"] = 4 }, p);
    var fanim = full.Log.Last(l => l.Cmd == Cmd.Animation).Payload;
    Check(fanim[0] == 1 && fanim[1] == 4, "full-size: Ripple stays mode 4", Convert.ToHexString(fanim));
}

Console.WriteLine("Button input (simulated hardware)");
if (profileFiles.Length > 0)
{
    var p = ProfileArchive.Load(profileFiles[0]);
    uint mask = 0;
    var mock = new MockDcpTransport();
    mock.Responder = (cmd, sub, payload) => cmd == 0x800 ? BitConverter.GetBytes(mask).Concat(new byte[8]).ToArray() : MockDevice.Respond(cmd, sub, payload);
    var ctl = new GoXlrController(mock);
    ctl.Initialize();
    ctl.ApplyProfile(p);
    ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = 0, ["state"] = 0 }, p);
    mask = 1u << 4; ctl.Poll();            // press fader 1 mute
    mask = 0; ctl.Poll();                  // quick release = tap
    Check(ctl.MuteState(0) == 1, "tap on fader 1 mute -> muted");
    mask = 1u << 4; ctl.Poll();
    Thread.Sleep(GoXlrController.HoldMs + 100);
    ctl.Poll();                            // hold fires while still pressed
    Check(ctl.MuteState(0) == 2, "hold 1.5 s -> mute to all");
    mask = 0; ctl.Poll();
    Check(ctl.MuteState(0) == 2, "release after hold is ignored");
    mask = 1u << 21; ctl.Poll(); mask = 0; ctl.Poll();
    Check(((JsonObject)ctl.StateJson()["effects"]!)["fx"]!.GetValue<bool>() != (p.GetInt("fxClear", "fxClearstate") == 1), "FX button toggles");
    mask = 1u << 5; ctl.Poll(); mask = 0; ctl.Poll();
    Check(((JsonObject)ctl.StateJson()["effects"]!)["bank"]!.GetValue<int>() == 1, "preset 2 button selects bank 2");
}

Console.WriteLine("Mic profiles");
var micFiles = Directory.Exists(Path.Combine(docs, "MicProfiles")) ? Directory.GetFiles(Path.Combine(docs, "MicProfiles"), "*.goxlrMicProfile") : Array.Empty<string>();
foreach (var file in micFiles)
{
    var mp = MicProfile.Load(file);
    var mock = new MockDcpTransport { Responder = MockDevice.Respond };
    var ctl = new GoXlrController(mock);
    ctl.ApplyMicProfile(mp);
    var name = Path.GetFileName(file);
    Check(mock.Log.Any(l => l.Cmd == Cmd.MicParams && l.Payload.Length >= 16), $"{name}: mic type + gain sent");
    var dsp = mock.Log.Where(l => l.Cmd == Cmd.EffectParams).SelectMany(l => Enumerable.Range(0, l.Payload.Length / 8)
        .Select(i => (Key: BinaryPrimitives.ReadUInt32LittleEndian(l.Payload.AsSpan(i * 8)), Val: BinaryPrimitives.ReadInt32LittleEndian(l.Payload.AsSpan(i * 8 + 4))))).ToList();
    var f1k = dsp.FirstOrDefault(d => d.Key == 0x11d);
    Check(f1k.Key == 0 || Math.Abs(f1k.Val - Encodings.EqFrequency(mp.Get(MicProfile.DspTree, "MIC_EQ_1KHZ_F"))) == 0, $"{name}: 1 kHz band frequency encoded");
    if (name == "Default (2).goxlrMicProfile")
    {
        // Bytes GoXLR App 1.6.4 sent for this mic profile (dcpcapture, 2026-12-09).
        const string official = "000000000000000000020300000038C20004030000004040000603000000F84100090300000090C10000040000000000010004000000A04002000400000050410300040000000000040004000000A040050004000000504106000400000000000700040000000000080004000000504100000500000000000100050000000000020005000000504103000500000000000400050000000000050005000000504106000500000000000700050000000000080005000000504100020600000000000003060000008040000406000000803F0006060000001041000706000000000000010700000010C9";
        var ours = mock.Log.Where(l => l.Cmd == Cmd.MicParams && l.Payload.Length == official.Length / 2).Select(l => Convert.ToHexString(l.Payload)).FirstOrDefault();
        Check(ours == official, $"{name}: float mic block matches the official app byte for byte", ours ?? "not sent");
        var f31 = dsp.FirstOrDefault(d => d.Key == 0x126);
        Check(f31.Val == 15, $"{name}: 31.5 Hz band encodes like the official app (15)", f31.Val.ToString());
    }
}

Console.WriteLine("Presets");
foreach (var file in Directory.Exists(Path.Combine(docs, "Presets")) ? Directory.GetFiles(Path.Combine(docs, "Presets"), "*.preset") : Array.Empty<string>())
{
    var pr = EffectPreset.Load(file);
    Check(EffectPreset.EffectTrees.All(t => pr.Root.Element(t) != null), $"{Path.GetFileName(file)}: all 7 effect trees");
}

Console.WriteLine("Audio");
{
    var sine = new float[48000 * 2 * 3];
    for (int i = 0; i < sine.Length / 2; i++) sine[i * 2] = sine[i * 2 + 1] = (float)Math.Sin(2 * Math.PI * 1000 * i / 48000);
    var lufs = Loudness.IntegratedLufs(new WavData { SampleRate = 48000, Channels = 2, Samples = sine });
    Check(Math.Abs(lufs - 0.0) < 0.3, "BS.1770: full-scale 1 kHz stereo sine ~ 0 LUFS", lufs.ToString("F2"));
    var rec = Directory.Exists(Path.Combine(docs, "Samples", "Recorded")) ? Directory.GetFiles(Path.Combine(docs, "Samples", "Recorded"), "*.wav").FirstOrDefault() : null;
    if (rec != null)
    {
        var w = WavData.Load(rec);
        Check(w.SampleRate == 48000 && w.Channels == 2 && w.Frames > 0, "reads an official 24-bit recording", $"{w.SampleRate} Hz {w.Channels} ch {w.Seconds:F1}s");
        var g = Loudness.NormalizedGain(w);
        Check(g > 0 && g < 1000, "normalisation gain computed", g.ToString("F3"));
    }
}

try { Directory.Delete(tmp, true); } catch { }
Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
