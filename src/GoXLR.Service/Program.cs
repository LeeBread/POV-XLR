using System.Diagnostics;

namespace GoXLR.Service;

/// <summary>
/// POV-XLR: a background tray service that owns the mixer connection.
/// The control panel is a separate window (a local web page) that can be closed at any
/// time; the mixer keeps working because this process keeps running in the tray.
/// </summary>
internal static class Program
{
    const string MutexName = @"Local\GoXLRControl.Service";

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--verify-installer")
        {
            var signer = DriverSetup.CheckFile(args[1]);
            File.WriteAllText(Path.Combine(AppSettings.Dir, "verify-installer.txt"), signer ?? "REJECTED");
            return signer != null ? 0 : 2;
        }
        // --mock-mini: test mode that behaves like a GoXLR Mini.
        bool mockMini = args.Contains("--mock-mini");
        bool mock = mockMini || args.Contains("--mock");
        bool background = args.Contains("--background");
        var settings = AppSettings.Load();
        if (mock) settings.UseMockSandbox();
        if (args.SkipWhile(a => a != "--port").Skip(1).FirstOrDefault() is { } p && int.TryParse(p, out var port))
            settings.Port = port;

        using var mutex = new Mutex(true, mock ? MutexName + ".Mock" : MutexName, out bool first);
        if (!first)
        {
            // Already running: ask that instance to bring up its window.
            ControlPanel.SignalRunningInstance();
            return 0;
        }

        Log.Write($"starting (mock={mock}{(mockMini ? " mini" : "")}, port={settings.Port}, pid={Environment.ProcessId})");
        if (!mock)
        {
            try { Autostart.Migrate(); } catch (Exception ex) { Log.Write("autostart migrate: " + ex.Message); }
            Application.EnableVisualStyles();
            DriverSetup.EnsureInstalled();
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("UNHANDLED: " + e.ExceptionObject);

        var device = new DeviceManager(settings, mock, mockMini);
        var web = new WebHost(settings, device);
        try { web.Start(); }
        catch (Exception ex)
        {
            Log.Write("web host failed: " + ex);
            MessageBox.Show($"POV-XLR could not start its local server on port {settings.Port}.\n\n{ex.Message}",
                "POV-XLR", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        device.Start();
        using var streamDeck = new StreamDeckBridge(device);
        if (!mock) streamDeck.Start();

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        using var tray = new TrayIcon(settings, device, mock);
        using var hotkeys = new Hotkeys(settings, device);
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        ControlPanel.Init(settings.Port);
        if (!background) ControlPanel.Open(settings.Port);
        Application.Run();

        Log.Write("stopping");
        ControlPanel.Shutdown();
        device.Dispose();
        web.Stop();
        return 0;
    }
}

/// <summary>
/// The control panel is a plain window inside this process (WebView2). It has no browser
/// profile, account sign-in, sync or extensions. Closing it never stops the service.
/// </summary>
public static class ControlPanel
{
    const string ShowEventName = @"Local\GoXLRControl.ShowPanel";
    static PanelWindow? _window;
    static SynchronizationContext? _ui;
    static EventWaitHandle? _showEvent;
    static RegisteredWaitHandle? _wait;

    /// <summary>Called once on the UI thread by the running instance.</summary>
    public static void Init(int port)
    {
        _ui = SynchronizationContext.Current;
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _wait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) => _ui?.Post(_ => Open(port), null), null, Timeout.Infinite, false);
    }

    /// <summary>Asks the already-running instance to show its window.</summary>
    public static void SignalRunningInstance()
    {
        try { using var ev = EventWaitHandle.OpenExisting(ShowEventName); ev.Set(); }
        catch (Exception ex) { Log.Write("could not reach running instance: " + ex.Message); }
    }

    public static void Open(int port)
    {
        if (_window is { IsDisposed: false })
        {
            if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
            _window.Show();
            _window.Activate();
            return;
        }
        _window = new PanelWindow($"http://127.0.0.1:{port}/");
        _window.FormClosed += (_, _) => _window = null;
        _window.Show();
    }

    public static void Shutdown()
    {
        _wait?.Unregister(null);
        _showEvent?.Dispose();
        _window?.Close();
    }
}

sealed class PanelWindow : Form
{
    readonly Microsoft.Web.WebView2.WinForms.WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly string _url;

    public PanelWindow(string url)
    {
        _url = url;
        Text = "POV-XLR";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new System.Drawing.Size(1280, 860);
        MinimumSize = new System.Drawing.Size(900, 600);
        BackColor = System.Drawing.Color.FromArgb(17, 17, 20);
        Icon = TrayIcon.AppIcon;
        Controls.Add(_web);
        Load += async (_, _) => await StartAsync();
    }

    async Task StartAsync()
    {
        try
        {
            var dataDir = Path.Combine(AppSettings.Dir, "webview");
            var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, dataDir,
                new Microsoft.Web.WebView2.Core.CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = false });
            await _web.EnsureCoreWebView2Async(env);
            var s = _web.CoreWebView2.Settings;
            s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            // Keep the panel on the local page; anything else opens in the user's normal browser.
            _web.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
            _web.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith(_url, StringComparison.OrdinalIgnoreCase)) { e.Cancel = true; OpenExternal(e.Uri); }
            };
            _web.CoreWebView2.Navigate(_url);
        }
        catch (Exception ex)
        {
            Log.Write("WebView2 unavailable, using default browser: " + ex.Message);
            OpenExternal(_url);
            Close();
        }
    }

    static void OpenExternal(string url)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write("browser launch failed: " + ex.Message); }
    }
}
