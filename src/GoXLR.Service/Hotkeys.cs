using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace GoXLR.Service;

/// <summary>
/// System-wide hotkeys (the official app's key bindings only worked while its window had focus).
/// Bindings live in settings.json as "Ctrl+Alt+F1" -> action, where action is one of:
///   profile:&lt;name&gt;                 load a profile
///   route:&lt;on|off|toggle&gt;:&lt;input&gt;:&lt;output&gt;   e.g. route:toggle:music:Stream
///   mute:&lt;0-3&gt;  /  cough             toggle a fader mute / the cough mute
///   fx | megaphone | robot | hardtune toggle an effect button
///   bank:&lt;1-6&gt;                     select an effect preset
/// </summary>
public sealed class Hotkeys : NativeWindow, IDisposable
{
    const int WmHotkey = 0x0312;
    const uint ModAlt = 1, ModCtrl = 2, ModShift = 4, ModWin = 8, ModNoRepeat = 0x4000;

    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    readonly AppSettings _settings;
    readonly DeviceManager _device;
    readonly Dictionary<int, string> _actions = new();
    int _nextId = 1;

    public Hotkeys(AppSettings settings, DeviceManager device)
    {
        _settings = settings;
        _device = device;
        CreateHandle(new CreateParams { Caption = "GoXLRControl.Hotkeys" });
        // Bindings change on the device thread; hotkeys must be (re)registered on this window's thread.
        device.HotkeysChanged += () => PostMessage(Handle, WmReload, IntPtr.Zero, IntPtr.Zero);
        Reload();
    }

    const int WmReload = 0x8000 + 0x47; // WM_APP + n
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);

    public void Reload()
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(Handle, id);
        _actions.Clear();
        foreach (var (combo, action) in _settings.Hotkeys)
        {
            if (!TryParse(combo, out var mods, out var vk)) { Log.Write("bad hotkey: " + combo); continue; }
            int id = _nextId++;
            if (RegisterHotKey(Handle, id, mods | ModNoRepeat, vk)) _actions[id] = action;
            else Log.Write($"hotkey {combo} is already used by another program");
        }
    }

    public static bool TryParse(string combo, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= ModCtrl; continue;
                case "alt": mods |= ModAlt; continue;
                case "shift": mods |= ModShift; continue;
                case "win": mods |= ModWin; continue;
            }
            if (Enum.TryParse<Keys>(raw, true, out var k)) vk = (uint)k;
            else if (raw.Length == 1 && char.IsDigit(raw[0])) vk = (uint)Keys.D0 + (uint)(raw[0] - '0');
            else return false;
        }
        return vk != 0;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey && _actions.TryGetValue((int)m.WParam, out var action))
            _ = Run(action);
        else if (m.Msg == WmReload)
            Reload();
        base.WndProc(ref m);
    }

    Task Run(string action)
    {
        var parts = action.Split(':');
        JsonObject? op = parts[0] switch
        {
            "profile" when parts.Length > 1 => new() { ["op"] = "loadProfile", ["name"] = string.Join(':', parts.Skip(1)) },
            "route" when parts.Length == 4 => RouteOp(parts[1], parts[2], parts[3]),
            "mute" when parts.Length == 2 => new() { ["op"] = "toggleMute", ["target"] = int.Parse(parts[1]) },
            "cough" => new() { ["op"] = "toggleMute", ["target"] = "cough" },
            "fx" or "megaphone" or "robot" or "hardtune" => new() { ["op"] = "toggleEffect", ["name"] = parts[0] },
            "bank" when parts.Length == 2 => new() { ["op"] = "setEffectBank", ["bank"] = int.Parse(parts[1]) - 1 },
            _ => null,
        };
        if (op == null) { Log.Write("unknown hotkey action: " + action); return Task.CompletedTask; }
        return _device.ApplyAsync(op);
    }

    JsonObject RouteOp(string mode, string input, string output)
    {
        bool on = mode switch
        {
            "on" => true,
            "off" => false,
            _ => _device.Snapshot()["mixer"]?["routing"]?[input]?[output]?.GetValue<bool>() != true,
        };
        return new() { ["op"] = "setRoute", ["input"] = input, ["output"] = output, ["on"] = on };
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(Handle, id);
        DestroyHandle();
    }
}
