using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace GoXLR.Service;

/// <summary>
/// Local-only HTTP + WebSocket server (127.0.0.1) serving the control panel and its API.
///   GET  /api/state          full state snapshot
///   POST /api/op             {"op": "...", ...} apply one change
///   GET  /api/profiles       profile / mic profile / preset lists
///   WS   /ws                 pushes {"type":"state", ...} snapshots and accepts ops
/// </summary>
public sealed class WebHost(AppSettings settings, DeviceManager device)
{
    WebApplication? _app;
    readonly List<WebSocket> _clients = new();
    readonly object _clientsLock = new();

    public void Start()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, WebRootPath = root });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{settings.Port}");
        var app = builder.Build();

        // Only accept requests addressed to this machine (defends against DNS-rebinding pages).
        app.Use(async (ctx, next) =>
        {
            var host = ctx.Request.Host.Host;
            if (host is not ("127.0.0.1" or "localhost")) { ctx.Response.StatusCode = 403; return; }
            await next();
        });
        app.UseWebSockets();
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = new PhysicalFileProvider(root) });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(root),
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
        });

        app.MapGet("/api/state", () => Results.Text(device.Snapshot().ToJsonString(), "application/json"));
        app.MapGet("/api/scribble/{fader:int}", (int fader) =>
            device.ScribblePreview(fader) is { } png ? Results.File(png, "image/png") : Results.NotFound());
        app.MapGet("/api/miclevel", async () => Results.Text((await device.ApplyAsync(new System.Text.Json.Nodes.JsonObject { ["op"] = "micLevel" })).ToJsonString(), "application/json"));
        app.MapGet("/api/profiles", () => Results.Text(device.Library().ToJsonString(), "application/json"));
        app.MapPost("/api/op", async (HttpContext ctx) =>
        {
            var node = await JsonNode.ParseAsync(ctx.Request.Body);
            if (node is not JsonObject op) return Results.BadRequest("expected object");
            var result = await device.ApplyAsync(op);
            return Results.Text(result.ToJsonString(), "application/json");
        });
        app.Map("/ws", HandleSocket);

        device.StateChanged += Broadcast;
        app.StartAsync().GetAwaiter().GetResult();
        _app = app;
        Log.Write($"web host listening on http://127.0.0.1:{settings.Port}/");
    }

    async Task HandleSocket(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        lock (_clientsLock) _clients.Add(ws);
        try
        {
            await Send(ws, Wrap("state", device.Snapshot()));
            await Send(ws, Wrap("library", device.Library()));
            var buf = new byte[64 * 1024];
            while (ws.State == WebSocketState.Open)
            {
                var sb = new StringBuilder();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                } while (!r.EndOfMessage);
                try
                {
                    if (JsonNode.Parse(sb.ToString()) is JsonObject op)
                    {
                        var res = await device.ApplyAsync(op);
                        if (op["id"] is JsonNode id) { res["id"] = id.DeepClone(); await Send(ws, Wrap("result", res)); }
                    }
                }
                catch (JsonException) { /* ignore malformed */ }
            }
        }
        catch (WebSocketException) { }
        finally { lock (_clientsLock) _clients.Remove(ws); }
    }

    static JsonObject Wrap(string type, JsonNode body) => new() { ["type"] = type, ["data"] = body };

    void Broadcast(JsonObject message)
    {
        WebSocket[] targets;
        lock (_clientsLock) targets = _clients.ToArray();
        if (targets.Length == 0) return;
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
        foreach (var ws in targets)
            _ = SendBytes(ws, bytes);
    }

    static Task Send(WebSocket ws, JsonNode node) => SendBytes(ws, Encoding.UTF8.GetBytes(node.ToJsonString()));

    static async Task SendBytes(WebSocket ws, byte[] bytes)
    {
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch { /* client went away */ }
    }

    public void Stop()
    {
        device.StateChanged -= Broadcast;
        try { _app?.StopAsync().Wait(2000); } catch { }
    }

    internal static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
}
