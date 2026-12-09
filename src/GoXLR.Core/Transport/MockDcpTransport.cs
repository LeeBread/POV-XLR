namespace GoXLR.Core.Transport;

/// <summary>
/// Offline stand-in for the mixer: records every frame and answers with a configurable reply.
/// Used by the self-tests and by the service's --mock mode so the UI can be exercised without hardware.
/// </summary>
public sealed class MockDcpTransport : IDcpTransport
{
    readonly object _lock = new();
    readonly List<(ushort Cmd, ushort Sub, byte[] Payload)> _log = new();
    ushort _seq;

    public Func<ushort, ushort, byte[], byte[]>? Responder { get; set; }
    public bool IsOpen { get; private set; } = true;
    public DeviceIdentity? Identity { get; }

    public MockDcpTransport(bool mini = false) => Identity = mini
        ? new(0x1220, DeviceIdentity.MiniProductId, 0x0100, "MOCK0000000", "TC-Helicon", "GoXLR Mini (mock)", 0)
        : new(0x1220, DeviceIdentity.FullSizeProductId, 0x0100, "MOCK0000000", "TC-Helicon", "GoXLR (mock)", 0);

    public IReadOnlyList<(ushort Cmd, ushort Sub, byte[] Payload)> Log { get { lock (_lock) return _log.ToArray(); } }
    public void ClearLog() { lock (_lock) _log.Clear(); }

    public byte[] Transact(ushort cmd, ushort sub, ReadOnlySpan<byte> payload, int maxReply = 1024)
    {
        lock (_lock)
        {
            if (!IsOpen) throw new DcpException(DcpError.NotConnected, "mock closed");
            if (cmd == 0 && sub == 0) _seq = 0;
            var p = payload.ToArray();
            _log.Add((cmd, sub, p));
            // Round-trip through the real framing so the parser is exercised too.
            var req = Dcp.BuildRequest(cmd, sub, _seq, p);
            var body = Responder?.Invoke(cmd, sub, p) ?? Array.Empty<byte>();
            var reply = Dcp.BuildRequest(cmd, sub, _seq, body);
            _ = req;
            var result = Dcp.ParseReply(reply, reply.Length, cmd, sub, _seq);
            _seq++;
            return result;
        }
    }

    public void Dispose() { lock (_lock) IsOpen = false; }
}
