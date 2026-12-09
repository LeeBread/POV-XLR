namespace GoXLR.Core.Transport;

/// <summary>One request/reply exchange with the mixer. Implementations must be thread-safe.</summary>
public interface IDcpTransport : IDisposable
{
    bool IsOpen { get; }
    DeviceIdentity? Identity { get; }

    /// <summary>Sends cmd/sub with payload and returns the reply payload.</summary>
    byte[] Transact(ushort cmd, ushort sub, ReadOnlySpan<byte> payload, int maxReply = 1024);
}

public sealed record DeviceIdentity(ushort VendorId, ushort ProductId, ushort Revision, string Serial,
    string Manufacturer, string Product, ushort ControlInterface)
{
    public const ushort FullSizeProductId = 0x8FE0;
    public const ushort MiniProductId = 0x8FE4;

    /// <summary>GoXLR Mini: USB product id 0x8FE4, as the official app compares it.</summary>
    public bool IsMini => ProductId == MiniProductId || Product.Contains("mini", StringComparison.OrdinalIgnoreCase);
}
