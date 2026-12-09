using System.Drawing;
using System.Drawing.Drawing2D;

namespace GoXLR.Service;

/// <summary>Tray icon and menu. Closing the control panel never stops the service; only "Exit" does.</summary>
public sealed class TrayIcon : IDisposable
{
    readonly NotifyIcon _icon;
    readonly AppSettings _settings;
    readonly DeviceManager _device;
    readonly ToolStripMenuItem _status = new("Starting...") { Enabled = false };
    readonly ToolStripMenuItem _profiles = new("Load profile");
    readonly ToolStripMenuItem _autostart = new("Start with Windows") { CheckOnClick = true };
    readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };

    /// <summary>The full multi-size POV-XLR icon, shared with the control panel window.</summary>
    public static Icon? AppIcon { get; } = LoadBrandIcon(null);

    /// <summary>Loads the embedded POV-XLR icon (Assets\pov-xlr.ico), optionally at one size.</summary>
    static Icon? LoadBrandIcon(Size? size)
    {
        try
        {
            using var s = typeof(TrayIcon).Assembly.GetManifestResourceStream("pov-xlr.ico");
            if (s == null) return null;
            return size is { } sz ? new Icon(s, sz) : new Icon(s);
        }
        catch (Exception ex) { Log.Write("icon load failed: " + ex.Message); return null; }
    }

    public TrayIcon(AppSettings settings, DeviceManager device, bool mock)
    {
        _settings = settings;
        _device = device;
        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open control panel", null, (_, _) => ControlPanel.Open(_settings.Port));
        menu.Items.Add(_profiles);
        menu.Items.Add(new ToolStripSeparator());
        _autostart.Checked = Autostart.Enabled;
        _autostart.Click += (_, _) =>
        {
            try { Autostart.Enabled = _autostart.Checked; }
            catch (Exception ex) { Log.Write("autostart: " + ex.Message); _autostart.Checked = Autostart.Enabled; }
        };
        menu.Items.Add(_autostart);
        menu.Items.Add("Open log folder", null, (_, _) =>
            System.Diagnostics.Process.Start("explorer.exe", AppSettings.Dir));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Application.Exit());
        menu.Opening += (_, _) => RebuildProfiles();

        _icon = new NotifyIcon
        {
            Icon = LoadBrandIcon(SystemInformation.SmallIconSize) ?? MakeIcon(mock),
            Text = mock ? "POV-XLR (test mode)" : "POV-XLR",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ControlPanel.Open(_settings.Port);
        _refresh.Tick += (_, _) => UpdateStatus();
        _refresh.Start();
        UpdateStatus();
    }

    void UpdateStatus()
    {
        var s = _device.StatusLine;
        _status.Text = s;
        var tip = "POV-XLR - " + s;
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    void RebuildProfiles()
    {
        _profiles.DropDownItems.Clear();
        foreach (var name in _device.ListProfiles())
        {
            var item = new ToolStripMenuItem(name) { Checked = name == _device.ActiveProfileName };
            item.Click += (_, _) => _device.Post(() => _device.LoadProfile(name));
            _profiles.DropDownItems.Add(item);
        }
        if (_profiles.DropDownItems.Count == 0) _profiles.DropDownItems.Add(new ToolStripMenuItem("(none found)") { Enabled = false });
    }

    /// <summary>Fallback tray glyph (a stylised fader) if the embedded icon cannot be loaded.</summary>
    static Icon MakeIcon(bool mock)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(mock ? Color.FromArgb(120, 120, 120) : Color.FromArgb(24, 24, 28));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var track = new Pen(Color.FromArgb(90, 90, 100), 3);
            using var accent = new SolidBrush(Color.FromArgb(0, 210, 200));
            foreach (var (x, y) in new[] { (9, 18), (16, 10), (23, 15) })
            {
                g.DrawLine(track, x, 7, x, 25);
                g.FillRectangle(accent, x - 3, y - 2, 6, 5);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        _refresh.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
    }
}
