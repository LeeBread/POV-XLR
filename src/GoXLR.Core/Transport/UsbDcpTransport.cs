using System.Buffers.Binary;
using System.Text;
using GoXLR.Core.Native;

namespace GoXLR.Core.Transport;

/// <summary>
/// Talks to the GoXLR through TC-Helicon's driver, mirroring the official app's sequence
/// (FUN_0061fb60 + TUsbDevice methods):
///   reset reply event -> vendor OUT (request 2) -> wait for device notification -> vendor IN (request 3).
/// </summary>
public sealed class UsbDcpTransport : IDcpTransport
{
    // Vendor request parameters observed at the official call sites.
    const int Recipient = 1;
    const int RequestType = 0;
    const uint TransferTimeoutMs = 1000;
    const int ReplyWaitMs = 1000;
    const int InRetries = 40;
    const int StatusStall = unchecked((int)0xEF000004);

    readonly object _lock = new();
    IntPtr _handle;
    ushort _seq;
    EventWaitHandle? _notifyEvent;

    public bool IsOpen => _handle != IntPtr.Zero;
    public DeviceIdentity? Identity { get; private set; }

    /// <summary>USB product IDs for TC-Helicon GoXLR devices (vendor 0x1220).</summary>
    public static readonly ushort VendorId = 0x1220;

    public static bool DriverInstalled => TusbAudio.IsInstalled;

    /// <summary>Finds and opens the first GoXLR. Returns null when none is attached.</summary>
    public static UsbDcpTransport? TryOpenFirst(out string? error)
    {
        error = null;
        if (!TusbAudio.IsInstalled) { error = "GoXLR driver is not installed"; return null; }
        // The official app checks for API 5.0 before any other call (FUN_00622280).
        if (TusbAudio.TUSBAUDIO_CheckApiVersion(5, 0) == 0) { error = $"GoXLR driver API too old (0x{TusbAudio.TUSBAUDIO_GetApiVersion():X8})"; return null; }
        int st = TusbAudio.TUSBAUDIO_EnumerateDevices();
        if (st != TusbAudio.StatusSuccess) { error = "EnumerateDevices: " + TusbAudio.StatusText(st); return null; }
        uint count = TusbAudio.TUSBAUDIO_GetDeviceCount();
        for (uint i = 0; i < count; i++)
        {
            if (TusbAudio.TUSBAUDIO_OpenDeviceByIndex(i, out var h) != TusbAudio.StatusSuccess) continue;
            var props = new byte[4096];
            if (TusbAudio.TUSBAUDIO_GetDeviceProperties(h, props) != TusbAudio.StatusSuccess)
            {
                TusbAudio.TUSBAUDIO_CloseDevice(h);
                continue;
            }
            var id = ParseProperties(props);
            if (id.VendorId != VendorId && !id.Product.Contains("GoXLR", StringComparison.OrdinalIgnoreCase))
            {
                TusbAudio.TUSBAUDIO_CloseDevice(h);
                continue;
            }
            // Same exclusive-access lock the official app takes, so the two can never drive the mixer at once.
            var mutex = AcquireDeviceMutex(h, out var mutexError);
            if (mutex == IntPtr.Zero)
            {
                TusbAudio.TUSBAUDIO_CloseDevice(h);
                error = mutexError;
                return null;
            }
            var t = new UsbDcpTransport { _handle = h, _mutex = mutex, Identity = id };
            t.RegisterNotifications();
            t.ReadGlobalData();
            return t;
        }
        error = count == 0 ? "No GoXLR found" : "No GoXLR among " + count + " driver devices";
        return null;
    }

    public const string OfficialAppHoldsDevice = "The official GoXLR App is using the mixer. Close it (including its tray icon) to let POV-XLR take over.";

    /// <summary>"Global\TCAT.Dice.Mutex." + device instance id with \ / &amp; replaced by '.' (FUN_006217d0).</summary>
    internal static string DeviceMutexName(string instanceId)
    {
        var chars = ("Global\\TCAT.Dice.Mutex." + instanceId).ToCharArray();
        for (int i = 7; i < chars.Length; i++)
            if (chars[i] is '\\' or '/' or '&') chars[i] = '.';
        return new string(chars);
    }

    static IntPtr AcquireDeviceMutex(IntPtr handle, out string? error)
    {
        error = null;
        const int chars = 0x105;
        var buf = new byte[chars * 2];
        if (TusbAudio.TUSBAUDIO_GetDeviceInstanceIdString(handle, buf, chars) != TusbAudio.StatusSuccess)
        {
            error = "Could not read the GoXLR device id";
            return IntPtr.Zero;
        }
        var id = Encoding.Unicode.GetString(buf);
        int z = id.IndexOf('\0');
        if (z >= 0) id = id[..z];
        var m = TusbAudio.CreateMutex(IntPtr.Zero, true, DeviceMutexName(id));
        int last = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        if (m == IntPtr.Zero) { error = $"Could not create the device lock (error {last})"; return IntPtr.Zero; }
        if (last == TusbAudio.ErrorAlreadyExists)
        {
            TusbAudio.CloseHandle(m);
            error = OfficialAppHoldsDevice;
            return IntPtr.Zero;
        }
        return m;
    }

    IntPtr _mutex;

    internal static DeviceIdentity ParseProperties(byte[] p)
    {
        static string W(byte[] b, int off) { var s = Encoding.Unicode.GetString(b, off, 256); int z = s.IndexOf('\0'); return z >= 0 ? s[..z] : s; }
        return new DeviceIdentity(
            (ushort)BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(0)),
            (ushort)BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(4)),
            (ushort)BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(8)),
            W(p, 12), W(p, 12 + 256), W(p, 12 + 512),
            (ushort)BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(784)));
    }

    public bool HasNotifications => _notifyEvent != null;
    /// <summary>DCP protocol version from the global block (word 2); 0 if unknown.</summary>
    public uint ProtocolVersion => GlobalData is { } g ? BinaryPrimitives.ReadUInt32LittleEndian(g.AsSpan(8)) : 0;
    /// <summary>24-byte DCP global block read on open (vendor IN request 0), as the official app does.</summary>
    public byte[]? GlobalData { get; private set; }

    void ReadGlobalData()
    {
        var buf = new byte[0x18];
        int st = TusbAudio.TUSBAUDIO_ClassVendorRequestIn(_handle, Recipient, RequestType, 0,
            Identity!.ControlInterface, 0, (uint)buf.Length, buf, out uint got, TransferTimeoutMs);
        if (st == TusbAudio.StatusSuccess && got == buf.Length) GlobalData = buf;
    }

    void RegisterNotifications()
    {
        _notifyEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
        int st = TusbAudio.TUSBAUDIO_RegisterDeviceNotification(_handle, 0xFFFFFFFF,
            _notifyEvent.SafeWaitHandle.DangerousGetHandle(), 0);
        if (st != TusbAudio.StatusSuccess) { _notifyEvent.Dispose(); _notifyEvent = null; }
    }

    void DrainNotifications()
    {
        var ev = new byte[64];
        var data = new byte[1024];
        for (int i = 0; i < 16; i++)
            if (TusbAudio.TUSBAUDIO_ReadDeviceNotification(_handle, ev, data, (uint)data.Length, out _) != TusbAudio.StatusSuccess)
                break;
    }

    public byte[] Transact(ushort cmd, ushort sub, ReadOnlySpan<byte> payload, int maxReply = 1024)
    {
        lock (_lock)
        {
            if (_handle == IntPtr.Zero) throw new DcpException(DcpError.NotConnected, "device not open");
            if (cmd == 0 && sub == 0) _seq = 0;   // reset command restarts the sequence (FUN_0061fb60)
            ushort seq = _seq;
            var req = Dcp.BuildRequest(cmd, sub, seq, payload);
            var ifc = Identity!.ControlInterface;

            _notifyEvent?.Reset();
            int st;
            if (cmd == 0 && sub == 0 && ProtocolVersion > 1)
            {
                // Protocol 2+: the reset is a bare vendor request 1 with no data (FUN_0061fb60).
                st = TusbAudio.TUSBAUDIO_ClassVendorRequestOut(_handle, Recipient, RequestType, 1,
                    ifc, 0, 0, null, out _, TransferTimeoutMs);
                Capture("OUT", 1, ifc, null, 0, st);
                if (st != TusbAudio.StatusSuccess) throw new DcpException(DcpError.Transfer, "dcp reset: " + TusbAudio.StatusText(st));
            }
            else
            {
                st = TusbAudio.TUSBAUDIO_ClassVendorRequestOut(_handle, Recipient, RequestType, Dcp.RequestOut,
                    ifc, 0, (uint)req.Length, req, out uint sent, TransferTimeoutMs);
                Capture("OUT", Dcp.RequestOut, ifc, req, req.Length, st);
                if (st != TusbAudio.StatusSuccess) throw new DcpException(DcpError.Transfer, "dcp transfer OUT: " + TusbAudio.StatusText(st));
                if (sent != req.Length) throw new DcpException(DcpError.Transfer, "dcp: short out transfer");
            }

            // The official app blocks until the device signals that the reply is ready (FUN_00621460).
            // Asking for the reply too early makes the device stall the request.
            if (_notifyEvent != null)
            {
                _notifyEvent.WaitOne(ReplyWaitMs);
                DrainNotifications();
            }
            else Thread.Sleep(5);

            var reply = new byte[maxReply + Dcp.HeaderSize];
            uint got = 0;
            for (int attempt = 0; ; attempt++)
            {
                st = TusbAudio.TUSBAUDIO_ClassVendorRequestIn(_handle, Recipient, RequestType, Dcp.RequestIn,
                    ifc, 0, (uint)reply.Length, reply, out got, TransferTimeoutMs);
                Capture("IN ", Dcp.RequestIn, ifc, reply, st == TusbAudio.StatusSuccess ? (int)got : 0, st);
                if (st == TusbAudio.StatusSuccess) break;
                if (st != StatusStall || attempt >= InRetries)
                    throw new DcpException(DcpError.Transfer, "dcp transfer IN: " + TusbAudio.StatusText(st));
                Thread.Sleep(5);   // reply not ready yet
            }
            _seq++;
            return Dcp.ParseReply(reply, (int)got, cmd, sub, seq);
        }
    }

    // Same line format as tools/dcpcapture, so the official and our traffic can be diffed.
    // Enabled while %LOCALAPPDATA%\GoXLRControl\capture\enable exists.
    static readonly string CaptureDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GoXLRControl", "capture");
    static void Capture(string dir, byte request, ushort value, byte[]? buf, int len, int status)
    {
        try
        {
            if (!File.Exists(Path.Combine(CaptureDir, "enable"))) return;
            var hex = buf == null || len == 0 ? "" : Convert.ToHexString(buf, 0, len);
            File.AppendAllText(Path.Combine(CaptureDir, "ours.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {dir} req={request} val={value} idx=0 len={len} st={status:X8} {hex}{Environment.NewLine}");
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_handle != IntPtr.Zero)
            {
                if (_notifyEvent != null) TusbAudio.TUSBAUDIO_RegisterDeviceNotification(_handle, 0, IntPtr.Zero, 0);
                TusbAudio.TUSBAUDIO_CloseDevice(_handle);
                _handle = IntPtr.Zero;
            }
            if (_mutex != IntPtr.Zero) { TusbAudio.CloseHandle(_mutex); _mutex = IntPtr.Zero; }
            _notifyEvent?.Dispose();
            _notifyEvent = null;
        }
    }
}
