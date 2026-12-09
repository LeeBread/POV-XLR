using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using GoXLR.Core;
using GoXLR.Core.Profiles;
using GoXLR.Core.Transport;

namespace GoXLR.Service;

/// <summary>
/// Owns the mixer. One worker thread does everything that touches the device, in order:
/// connect/reconnect, apply the active profile, poll buttons/faders, run button logic,
/// and apply changes posted by the control panel, hotkeys or the tray menu.
/// </summary>
public sealed class DeviceManager : IDisposable
{
    readonly AppSettings _settings;
    readonly bool _mock;
    readonly bool _mockMini;
    readonly BlockingCollection<Action> _queue = new();
    readonly Thread _worker;
    readonly CancellationTokenSource _cts = new();

    IDcpTransport? _transport;
    GoXlrController? _ctl;
    ProfileArchive? _profile;
    MicProfile? _micProfile;
    string _status = "Starting...";
    DateTime _lastConnectAttempt = DateTime.MinValue;
    DateTime _profileDirtySince = DateTime.MinValue;

    public event Action<JsonObject>? StateChanged;
    public event Action? HotkeysChanged;

    readonly Audio.Sampler _sampler;

    public DeviceManager(AppSettings settings, bool mock, bool mockMini = false)
    {
        _settings = settings;
        _mock = mock;
        _mockMini = mockMini;
        _worker = new Thread(Run) { IsBackground = true, Name = "GoXLR device" };
        _sampler = new Audio.Sampler(() => _profile, settings.SamplesDir);
        _sampler.Changed += () => Post(() =>
        {
            try { _ctl?.RefreshButtons(); } catch (Exception ex) { Log.Write("LED refresh failed: " + ex.Message); }
            MarkDirty();
            Publish();
        });
    }

    public string StatusLine => _status;
    public bool IsConnected => _ctl != null;
    public string? ActiveProfileName => _profile?.Name;

    public void Start() => _worker.Start();

    /// <summary>Queues work onto the device thread.</summary>
    public void Post(Action a) { if (!_queue.IsAddingCompleted) _queue.Add(a); }

    public Task<JsonObject> ApplyAsync(JsonObject op)
    {
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { tcs.SetResult(Apply(op)); }
            catch (Exception ex) { Log.Write("op failed: " + ex); tcs.SetResult(new JsonObject { ["ok"] = false, ["error"] = ex.Message }); }
        });
        return tcs.Task;
    }

    // ---------------------------------------------------------------- worker

    void Run()
    {
        LoadInitialProfiles();
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                EnsureConnected();
                // Drain queued work, then poll the hardware.
                var waitMs = _ctl != null ? GoXlrController.PollIntervalMs : 250;
                if (_queue.TryTake(out var work, waitMs, _cts.Token))
                {
                    work();
                    while (_queue.TryTake(out work)) work();
                }
                if (_ctl != null)
                {
                    var changed = _ctl.Poll();
                    if (changed) Publish();
                }
                AutoSave();
            }
            catch (OperationCanceledException) { break; }
            catch (DcpException ex) when (ex.Kind is DcpError.Transfer or DcpError.NotConnected or DcpError.HeaderNotReceived)
            {
                Log.Write("device lost: " + ex.Message);
                Disconnect("Disconnected - retrying");
            }
            catch (Exception ex)
            {
                Log.Write("worker error: " + ex);
                Thread.Sleep(200);
            }
        }
        Disconnect("Stopped");
    }

    void EnsureConnected()
    {
        if (_ctl != null) return;
        if (DateTime.UtcNow - _lastConnectAttempt < TimeSpan.FromSeconds(2)) return;
        _lastConnectAttempt = DateTime.UtcNow;

        string? error = null;
        _transport = _mock ? new MockDcpTransport(_mockMini) { Responder = MockDevice.Respond } : UsbDcpTransport.TryOpenFirst(out error);
        if (_transport == null)
        {
            SetStatus(error ?? "No GoXLR found");
            return;
        }
        try
        {
            var ctl = new GoXlrController(_transport) { Sampler = _sampler };
            ctl.ButtonEvent += OnButtonEvent;
            ctl.Initialize();
            _ctl = ctl;
            if (_profile != null) { _ctl.ApplyProfile(_profile); PushScribbles(); }
            if (_micProfile != null) _ctl.ApplyMicProfile(_micProfile);
            SetStatus($"Connected: {_transport.Identity?.Product} ({_ctl.FirmwareText})");
            Log.Write($"connected {_transport.Identity}");
        }
        catch (Exception ex)
        {
            Log.Write("init failed: " + ex);
            Disconnect("Init failed: " + ex.Message);
        }
    }

    void Disconnect(string status)
    {
        if (_ctl != null) _ctl.ButtonEvent -= OnButtonEvent;
        _ctl = null;
        try { _transport?.Dispose(); } catch { }
        _transport = null;
        SetStatus(status);
    }

    void SetStatus(string s)
    {
        if (_status == s) return;
        _status = s;
        Publish();
    }

    void OnButtonEvent(ButtonEvent e)
    {
        // Button logic lives in the controller; mark the profile dirty so state (mutes, effect
        // toggles, selected bank) is saved like the official app does.
        if (e.ChangesProfile) { Log.Write("profile change from mixer: " + e); MarkDirty(); }
        Publish();
    }

    // ---------------------------------------------------------------- profiles

    void LoadInitialProfiles()
    {
        try
        {
            // First run: carry on from whatever the official app had loaded last.
            var official = OfficialAppSettings();
            var name = _settings.LastProfile ?? official.Profile;
            if (name == null || !File.Exists(ProfilePath(name)))
                name = ListProfiles().FirstOrDefault(n => n == "Default") ?? ListProfiles().FirstOrDefault();
            if (name != null) _profile = ProfileArchive.Load(ProfilePath(name));

            var mic = _settings.LastMicProfile ?? official.Mic;
            if (mic == null || !File.Exists(MicProfilePath(mic)))
                mic = ListMicProfiles().FirstOrDefault(n => n == "Default") ?? ListMicProfiles().FirstOrDefault();
            if (mic != null) _micProfile = MicProfile.Load(MicProfilePath(mic));
        }
        catch (Exception ex) { Log.Write("initial profile load failed: " + ex.Message); }
    }

    /// <summary>Reads lastLoadedProfile / LastLoadedMicProfile from %APPDATA%\TC-Helicon\GoXLR\GoXLR.settings.</summary>
    static (string? Profile, string? Mic) OfficialAppSettings()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TC-Helicon", "GoXLR", "GoXLR.settings");
            if (!File.Exists(path)) return (null, null);
            var values = System.Xml.Linq.XDocument.Load(path).Descendants("VALUE")
                .Where(v => v.Attribute("name") != null)
                .GroupBy(v => (string)v.Attribute("name")!)
                .ToDictionary(g => g.Key, g => (string?)g.First().Attribute("val"));
            static string? Stem(string? file) => string.IsNullOrEmpty(file) ? null : Path.GetFileNameWithoutExtension(file);
            return (Stem(values.GetValueOrDefault("lastLoadedProfile")), Stem(values.GetValueOrDefault("LastLoadedMicProfile")));
        }
        catch (Exception ex) { Log.Write("could not read official app settings: " + ex.Message); return (null, null); }
    }

    string ProfilePath(string name) => Path.Combine(_settings.ProfilesDir, name + ".goxlr");
    string MicProfilePath(string name) => Path.Combine(_settings.MicProfilesDir, name + ".goxlrMicProfile");

    public IEnumerable<string> ListProfiles() => SafeList(_settings.ProfilesDir, "*.goxlr");
    public IEnumerable<string> ListMicProfiles() => SafeList(_settings.MicProfilesDir, "*.goxlrMicProfile");
    public IEnumerable<string> ListPresets() => SafeList(_settings.PresetsDir, "*.preset");

    static IEnumerable<string> SafeList(string dir, string pattern) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, pattern).Select(Path.GetFileNameWithoutExtension).OfType<string>().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList()
            : Enumerable.Empty<string>();

    public void LoadProfile(string name)
    {
        SaveIfDirty();
        _profile = ProfileArchive.Load(ProfilePath(name));
        _settings.LastProfile = name;
        _settings.Save();
        _ctl?.ApplyProfile(_profile);
        PushScribbles();
        Publish();
    }

    // ---------------------------------------------------------------- fader screens

    int _scribbleVersion;

    void PushScribbles()
    {
        _scribbleVersion++;
        if (_ctl == null || _profile == null) return;
        for (int i = 0; i < 4; i++)
            if (ScribbleImages.ForFader(_profile, i) is { } bmp) _ctl.SetScribble(i, bmp);
    }

    /// <summary>PNG preview of what a fader screen shows (or would show once connected).</summary>
    public byte[]? ScribblePreview(int fader)
    {
        if (fader is < 0 or > 3) return null;
        var bmp = _ctl?.GetScribble(fader) ?? (_profile != null ? ScribbleImages.ForFader(_profile, fader) : null);
        return bmp == null ? null : ScribbleImages.ToPreviewPng(bmp);
    }

    public void LoadMicProfile(string name)
    {
        _micProfile = MicProfile.Load(MicProfilePath(name));
        _settings.LastMicProfile = name;
        _settings.Save();
        _ctl?.ApplyMicProfile(_micProfile);
        Publish();
    }

    readonly HashSet<string> _backedUp = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>First save of each file per session keeps a copy in %LOCALAPPDATA%\GoXLRControl\backups.</summary>
    void BackupOnce(string path)
    {
        if (!File.Exists(path) || !_backedUp.Add(path)) return;
        var dir = Path.Combine(AppSettings.Dir, "backups");
        Directory.CreateDirectory(dir);
        File.Copy(path, Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(path)} {DateTime.Now:yyyy-MM-dd HHmmss}{Path.GetExtension(path)}"), true);
    }

    void MarkDirty() { if (_profileDirtySince == DateTime.MinValue) _profileDirtySince = DateTime.UtcNow; }

    void AutoSave()
    {
        if (_settings.AutoSaveProfile && _profileDirtySince != DateTime.MinValue &&
            DateTime.UtcNow - _profileDirtySince > TimeSpan.FromSeconds(3))
            SaveIfDirty();
    }

    void SaveIfDirty()
    {
        if (_profileDirtySince == DateTime.MinValue || _profile == null) return;
        _profileDirtySince = DateTime.MinValue;
        try
        {
            var path = ProfilePath(_profile.Name);
            BackupOnce(path);
            _ctl?.WriteStateToProfile(_profile);
            _profile.Save(path);
            Log.Write("saved profile " + _profile.Name);
        }
        catch (Exception ex) { Log.Write("profile save failed: " + ex.Message); }
    }

    // ---------------------------------------------------------------- ops

    JsonObject Apply(JsonObject op)
    {
        var kind = (string?)op["op"] ?? "";
        switch (kind)
        {
            case "loadProfile": LoadProfile((string)op["name"]!); break;
            case "loadMicProfile": LoadMicProfile((string)op["name"]!); break;
            case "saveProfile": MarkDirty(); SaveIfDirty(); break;
            case "setScribbleImage":
            {
                if (_profile == null) break;
                int fader = (int)op["fader"]!;
                var data = (string)op["data"]!;
                int comma = data.IndexOf(',');
                if (data.StartsWith("data:", StringComparison.Ordinal) && comma > 0) data = data[(comma + 1)..];
                var png = ScribbleImages.ConvertPicture(Convert.FromBase64String(data),
                    dither: (bool?)op["dither"] ?? true, invert: (bool?)op["invert"] ?? false, fill: (bool?)op["fill"] ?? false);
                _profile.Extras[ScribbleImages.CustomEntry(fader)] = png;
                PushScribbles();
                MarkDirty();
                break;
            }
            case "clearScribbleImage":
            {
                if (_profile == null) break;
                _profile.Extras.Remove(ScribbleImages.CustomEntry((int)op["fader"]!));
                PushScribbles();
                MarkDirty();
                break;
            }
            case "micLevel":
                return new JsonObject { ["ok"] = _ctl != null, ["level"] = _ctl?.ReadMicLevel() ?? -1 };
            case "saveProfileAs":
            {
                if (_profile == null) break;
                var name = SanitizeName((string)op["name"]!);
                _ctl?.WriteStateToProfile(_profile);
                var copy = _profile.Clone();
                copy.Name = name;
                copy.Save(ProfilePath(name));
                _profile = copy;
                _settings.LastProfile = name;
                _settings.Save();
                break;
            }
            case "saveMicProfile":
            {
                if (_micProfile == null) break;
                var path = MicProfilePath(_micProfile.Name);
                BackupOnce(path);
                _micProfile.Save(path);
                Log.Write("saved mic profile " + _micProfile.Name);
                break;
            }
            case "saveMicProfileAs":
            {
                if (_micProfile == null) break;
                var name = SanitizeName((string)op["name"]!);
                _micProfile.Name = name;
                _micProfile.Save(MicProfilePath(name));
                _settings.LastMicProfile = name;
                _settings.Save();
                break;
            }
            case "deleteProfile":
            case "deleteMicProfile":
            {
                // Deleted files go to the Recycle Bin so they can be restored; the loaded one is kept.
                bool mic = kind == "deleteMicProfile";
                var name = (string)op["name"]!;
                if (name == (mic ? _micProfile?.Name : _profile?.Name))
                    return new JsonObject { ["ok"] = false, ["error"] = "Load a different profile before deleting this one." };
                var path = mic ? MicProfilePath(name) : ProfilePath(name);
                if (!File.Exists(path)) break;
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                Log.Write($"moved {(mic ? "mic profile" : "profile")} {name} to the Recycle Bin");
                break;
            }
            case "loadPresetIntoBank":
            {
                var name = (string)op["name"]!;
                int bank = (int)op["bank"]!;
                var preset = EffectPreset.Load(Path.Combine(_settings.PresetsDir, name + ".preset"));
                if (_ctl != null) _ctl.LoadPresetIntoBank(bank, preset);
                else if (_profile != null) new GoXlrController(new MockDcpTransport()).LoadPresetIntoBankOffline(_profile, bank, preset);
                MarkDirty();
                break;
            }
            case "setHotkey":
            {
                var combo = ((string)op["combo"]!).Trim();
                if (!Hotkeys.TryParse(combo, out _, out _)) return new JsonObject { ["ok"] = false, ["error"] = "Could not understand that key combination" };
                _settings.Hotkeys[combo] = (string)op["action"]!;
                _settings.Save();
                HotkeysChanged?.Invoke();
                break;
            }
            case "removeHotkey":
                _settings.Hotkeys.Remove((string)op["combo"]!);
                _settings.Save();
                HotkeysChanged?.Invoke();
                break;
            case "toggleMute":
            {
                if (_ctl == null) return new JsonObject { ["ok"] = false, ["error"] = "GoXLR not connected" };
                var target = op["target"]!;
                var st = _ctl.StateJson();
                int current = (string?)(target as JsonValue)?.ToString() == "cough"
                    ? (int)st["cough"]!["mute"]! : (int)st["faders"]![(int)target]!["mute"]!;
                _ctl.ApplyOp(new JsonObject { ["op"] = "setMute", ["target"] = target.DeepClone(), ["state"] = current == 0 ? 1 : 0 }, _profile);
                MarkDirty();
                break;
            }
            case "toggleEffect":
            {
                if (_ctl == null) return new JsonObject { ["ok"] = false, ["error"] = "GoXLR not connected" };
                var name = (string)op["name"]!;
                bool on = (bool)_ctl.StateJson()["effects"]![name]!;
                _ctl.ApplyOp(new JsonObject { ["op"] = "setEffectToggle", ["name"] = name, ["on"] = !on }, _profile);
                MarkDirty();
                break;
            }
            case "samplerAddTrack":
                _sampler.AddTrack((int)op["bank"]!, (int)op["pad"]!, (string)op["file"]!);
                break;
            case "samplerSetMode":
                _sampler.SetMode((int)op["bank"]!, (int)op["pad"]!, (string)op["mode"]!, (string?)op["order"]);
                break;
            case "samplerClear":
                _sampler.ClearPad((int)op["bank"]!, (int)op["pad"]!);
                break;
            case "samplerPreview":
                _sampler.Preview((int)op["bank"]!, (int)op["pad"]!);
                break;
            case "samplerStop":
                _sampler.StopAll();
                break;
            case "setSetting":
                if ((string?)op["key"] == "autostart" && !_mock) Autostart.Enabled = (bool)op["value"]!;
                if ((string?)op["key"] == "autosave") { _settings.AutoSaveProfile = (bool)op["value"]!; _settings.Save(); }
                break;
            default:
                if (_ctl == null) return new JsonObject { ["ok"] = false, ["error"] = "GoXLR not connected" };
                if (!_ctl.ApplyOp(op, _profile)) return new JsonObject { ["ok"] = false, ["error"] = "unknown op " + kind };
                MarkDirty();
                break;
        }
        Publish();
        return new JsonObject { ["ok"] = true };
    }

    static string SanitizeName(string n)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        return n.Trim().Length == 0 ? "Profile" : n.Trim();
    }

    // ---------------------------------------------------------------- state

    public JsonObject Snapshot()
    {
        var o = new JsonObject
        {
            ["status"] = _status,
            ["connected"] = _ctl != null,
            ["mock"] = _mock,
            ["device"] = _transport?.Identity is { } id ? new JsonObject
            {
                ["product"] = id.Product, ["serial"] = id.Serial, ["mini"] = id.IsMini,
                ["firmware"] = _ctl?.FirmwareText,
            } : null,
            ["profile"] = _profile?.Name,
            ["micProfile"] = _micProfile?.Name,
            ["autostart"] = SafeAutostart(),
            ["autosave"] = _settings.AutoSaveProfile,
            ["hotkeys"] = new JsonObject(_settings.Hotkeys.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
        };
        o["mixer"] = _ctl?.StateJson() ?? (_profile != null ? GoXlrController.ProfileJson(_profile) : null);
        o["mic"] = _micProfile?.ToJson();
        o["samplerPads"] = SamplerJson();
        o["scribbles"] = new JsonObject
        {
            ["version"] = _scribbleVersion,
            ["custom"] = new JsonArray(Enumerable.Range(0, 4).Select(i => (JsonNode?)(_profile != null && ScribbleImages.HasCustom(_profile, i))).ToArray()),
        };
        return o;
    }

    JsonArray SamplerJson()
    {
        var banks = new JsonArray();
        for (int b = 0; b < 3; b++)
        {
            var pads = new JsonArray();
            for (int p = 0; p < 4; p++)
                pads.Add(new JsonObject
                {
                    ["state"] = _sampler.PadState(b, p).ToString(),
                    ["mode"] = _sampler.Mode(b, p),
                    ["order"] = _sampler.Order(b, p),
                    ["tracks"] = new JsonArray(_sampler.Tracks(b, p).Select(t => (JsonNode)Path.GetFileName(t.File)).ToArray()),
                });
            banks.Add(pads);
        }
        return banks;
    }

    static bool SafeAutostart() { try { return Autostart.Enabled; } catch { return false; } }

    public JsonObject Library() => new()
    {
        ["profiles"] = new JsonArray(ListProfiles().Select(n => (JsonNode)n!).ToArray()),
        ["micProfiles"] = new JsonArray(ListMicProfiles().Select(n => (JsonNode)n!).ToArray()),
        ["presets"] = new JsonArray(ListPresets().Select(n => (JsonNode)n!).ToArray()),
        ["samples"] = new JsonArray(ListSamples().Select(n => (JsonNode)n!).ToArray()),
    };

    IEnumerable<string> ListSamples() =>
        Directory.Exists(_settings.SamplesDir)
            ? Directory.EnumerateFiles(_settings.SamplesDir, "*.wav", SearchOption.AllDirectories).OrderByDescending(f => f).Take(500).ToList()
            : Enumerable.Empty<string>();

    void Publish()
    {
        try { StateChanged?.Invoke(new JsonObject { ["type"] = "state", ["data"] = Snapshot() }); }
        catch (Exception ex) { Log.Write("publish failed: " + ex.Message); }
    }

    public void Dispose()
    {
        try { _sampler.Dispose(); } catch { }
        try { SaveIfDirty(); } catch { }
        _cts.Cancel();
        _queue.CompleteAdding();
        _worker.Join(3000);
    }
}
