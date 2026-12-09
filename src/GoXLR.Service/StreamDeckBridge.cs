using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace GoXLR.Service;

/// <summary>
/// Compatibility with TC-Helicon's Stream Deck plugin (com.tchelicon.goxlr). The plugin hosts a WebSocket
/// server on port 6805 and relays Stream Deck SDK events; the GoXLR app connects to it as a client at
/// ws://127.0.0.1:6805/?GOXLRApp. This class plays that client role so existing Stream Deck keys keep working:
///   com.tchelicon.goxlr.profilechange  settings {SelectedProfile}
///   com.tchelicon.goxlr.routingtable   settings {RoutingInput, RoutingOutput, RoutingAction}
/// </summary>
public sealed class StreamDeckBridge : IDisposable
{
    const string ProfileAction = "com.tchelicon.goxlr.profilechange";
    const string RoutingAction = "com.tchelicon.goxlr.routingtable";

    static readonly Dictionary<string, string> Inputs = new()
    {
        ["Mic"] = "mic", ["Chat"] = "chat", ["Music"] = "music", ["Game"] = "game", ["Console"] = "console",
        ["Line In"] = "lineIn", ["System"] = "system", ["Samples"] = "sample",
    };
    static readonly Dictionary<string, string> Outputs = new()
    {
        ["Headphones"] = "HP", ["Broadcast Mix"] = "Stream", ["Line Out"] = "LineOut", ["Chat Mic"] = "Chat", ["Sampler"] = "Sampler",
    };

    readonly DeviceManager _device;
    readonly CancellationTokenSource _cts = new();
    readonly Dictionary<string, (string Action, JsonObject Settings)> _keys = new();
    readonly object _lock = new();
    ClientWebSocket? _ws;

    public StreamDeckBridge(DeviceManager device)
    {
        _device = device;
        _device.StateChanged += msg => { _ = PushKeyStates(); };
    }

    public void Start() => _ = Task.Run(RunAsync);

    async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            // Only take over the plugin while we own the mixer; otherwise the official app may be its client.
            if (!_device.IsConnected)
            {
                try { await Task.Delay(2000, _cts.Token); } catch { break; }
                continue;
            }
            try
            {
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri("ws://127.0.0.1:6805/?GOXLRApp"), _cts.Token);
                _ws = ws;
                Log.Write("stream deck plugin connected");
                await ReceiveLoop(ws);
            }
            catch (OperationCanceledException) { break; }
            catch { /* plugin not running; retry quietly */ }
            _ws = null;
            try { await Task.Delay(5000, _cts.Token); } catch { break; }
        }
    }

    async Task ReceiveLoop(ClientWebSocket ws)
    {
        var buf = new byte[64 * 1024];
        while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
        {
            var sb = new StringBuilder();
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buf, _cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) return;
                sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
            } while (!r.EndOfMessage);
            try { if (JsonNode.Parse(sb.ToString()) is JsonObject msg) await Handle(msg); }
            catch (Exception ex) { Log.Write("stream deck message error: " + ex.Message); }
        }
    }

    async Task Handle(JsonObject msg)
    {
        var ev = (string?)msg["event"];
        var ctx = (string?)msg["context"];
        var action = (string?)msg["action"];
        var settings = msg["payload"]?["settings"] as JsonObject;

        switch (ev)
        {
            case "willAppear":
            case "didReceiveSettings":
                if (ctx != null && action != null)
                    lock (_lock) _keys[ctx] = (action, (JsonObject?)settings?.DeepClone() ?? new JsonObject());
                await PushKeyStates();
                break;
            case "willDisappear":
                if (ctx != null) lock (_lock) _keys.Remove(ctx);
                break;
            case "propertyInspectorDidAppear":
            case "sendToPlugin":
                if (action == ProfileAction && ctx != null)
                    await Send(new JsonObject
                    {
                        ["event"] = "sendToPropertyInspector", ["context"] = ctx, ["action"] = ProfileAction,
                        ["payload"] = new JsonObject { ["Profiles"] = new JsonArray(_device.ListProfiles().Select(p => (JsonNode)p!).ToArray()) },
                    });
                break;
            case "keyDown":
                if (action == ProfileAction && (string?)settings?["SelectedProfile"] is { Length: > 0 } profile)
                    await _device.ApplyAsync(new JsonObject { ["op"] = "loadProfile", ["name"] = profile });
                else if (action == RoutingAction && settings != null)
                    await ApplyRouting(settings);
                break;
        }
    }

    async Task ApplyRouting(JsonObject s)
    {
        if (!Inputs.TryGetValue((string?)s["RoutingInput"] ?? "", out var input)) return;
        if (!Outputs.TryGetValue((string?)s["RoutingOutput"] ?? "", out var output)) return;
        bool? on = (string?)s["RoutingAction"] switch { "Turn On" => true, "Turn Off" => false, _ => null };
        on ??= !IsRouted(input, output);
        await _device.ApplyAsync(new JsonObject { ["op"] = "setRoute", ["input"] = input, ["output"] = output, ["on"] = on });
    }

    bool IsRouted(string input, string output) =>
        _device.Snapshot()["mixer"]?["routing"]?[input]?[output]?.GetValue<bool>() == true;

    async Task PushKeyStates()
    {
        if (_ws?.State != WebSocketState.Open) return;
        (string Ctx, string Action, JsonObject Settings)[] keys;
        lock (_lock) keys = _keys.Select(k => (k.Key, k.Value.Action, k.Value.Settings)).ToArray();
        foreach (var (ctx, action, s) in keys)
        {
            int state;
            if (action == ProfileAction) state = (string?)s["SelectedProfile"] == _device.ActiveProfileName ? 1 : 0;
            else if (action == RoutingAction &&
                     Inputs.TryGetValue((string?)s["RoutingInput"] ?? "", out var i) &&
                     Outputs.TryGetValue((string?)s["RoutingOutput"] ?? "", out var o)) state = IsRouted(i, o) ? 1 : 0;
            else continue;
            await Send(new JsonObject { ["event"] = "setState", ["context"] = ctx, ["payload"] = new JsonObject { ["state"] = state } });
        }
    }

    readonly SemaphoreSlim _sendLock = new(1, 1);

    async Task Send(JsonObject o)
    {
        var ws = _ws;
        if (ws?.State != WebSocketState.Open) return;
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(o.ToJsonString()), WebSocketMessageType.Text, true, _cts.Token); }
        catch { }
        finally { _sendLock.Release(); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _ws?.Abort(); } catch { }
    }
}
