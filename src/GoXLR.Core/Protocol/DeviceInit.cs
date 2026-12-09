using System.Buffers.Binary;
using System.Text;

namespace GoXLR.Core.Protocol;

/// <summary>
/// Connect-time sequence, following FUN_0061f4e0 and the About page queries:
/// reset (0/0), system info (0/2), firmware versions (0x80f/0), serial number (0x80f/1).
/// The DICE category/capability probes the official app also runs are diagnostics for its
/// generic DICE layer and are not needed to control the mixer.
/// </summary>
public static class DeviceInit
{
    public const ushort CmdButtonStates = 0x800;
    public const ushort CmdMicLevel = 0x80c;
    public const ushort CmdHardwareInfo = 0x80f;

    public sealed record Step(ushort Cmd, ushort Sub, byte[] Payload, int MaxReply, bool Optional,
        Action<GoXlrController, byte[]>? OnReply = null);

    public static readonly Step[] Sequence =
    {
        new(0, 0, Array.Empty<byte>(), 64, Optional: false),
        new(0, 2, Array.Empty<byte>(), 0x70, Optional: true),
        new(CmdHardwareInfo, 0, Array.Empty<byte>(), 0x18, Optional: true, (c, r) => c.SetFirmware(FirmwareString(r))),
        new(CmdHardwareInfo, 1, Array.Empty<byte>(), 0x30, Optional: true, (c, r) => c.SetSerial(SerialString(r))),
    };

    /// <summary>u32@0: major=(w>>12)&amp;0xF, minor=(w>>8)&amp;0xF, patch=w&amp;0xFF; build=u32@4 (FUN_00727360).</summary>
    public static string FirmwareString(byte[] r)
    {
        if (r.Length < 8) return "unknown";
        uint w = BinaryPrimitives.ReadUInt32LittleEndian(r);
        uint build = BinaryPrimitives.ReadUInt32LittleEndian(r.AsSpan(4));
        return $"{(w >> 12) & 0xF}.{(w >> 8) & 0xF}.{w & 0xFF}.{build}";
    }

    public static string SerialString(byte[] r)
    {
        var s = Encoding.ASCII.GetString(r);
        int z = s.IndexOf('\0');
        return (z >= 0 ? s[..z] : s).Trim();
    }
}
