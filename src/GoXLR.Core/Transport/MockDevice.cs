using System.Text;

namespace GoXLR.Core.Transport;

/// <summary>Plausible replies for the mock transport so the service runs end to end without hardware.</summary>
public static class MockDevice
{
    public static byte[] Respond(ushort cmd, ushort sub, byte[] payload) => (cmd, sub) switch
    {
        (0, 2) => new byte[0x70],
        (0x80f, 0) => new byte[] { 0x10, 0x14, 0, 0, 0x2a, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
        (0x80f, 1) => Encoding.ASCII.GetBytes("MOCK-SERIAL\0"),
        (0x800, _) => new byte[12],
        (0x80c, _) => new byte[2],
        _ => Array.Empty<byte>(),
    };
}
