using System.Buffers.Binary;

namespace GoXLR.Core.Transport;

/// <summary>
/// DCP (TC Applied Technologies DICE Command Protocol) framing, as built by FUN_0061fb60
/// in the official app:
///   u32 word0 = (cmd &amp; 0xFFF) &lt;&lt; 12 | (sub &amp; 0xFFF)
///   u32 word1 = seq &lt;&lt; 16 | payloadLength
///   u32 word2 = 0   (in replies: error status, 0 = OK)
///   u32 word3 = 0
///   payload...
/// Requests go out with vendor request 2; replies come back with vendor request 3.
/// The reply must echo word0 and the sequence number.
/// </summary>
public static class Dcp
{
    public const int HeaderSize = 16;
    public const byte RequestReset = 1;
    public const byte RequestOut = 2;
    public const byte RequestIn = 3;

    public static uint Word0(ushort cmd, ushort sub) => ((uint)(cmd & 0xFFF) << 12) | (uint)(sub & 0xFFF);

    public static byte[] BuildRequest(ushort cmd, ushort sub, ushort seq, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 0xFFFF) throw new ArgumentException("payload too large");
        var buf = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), Word0(cmd, sub));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), ((uint)seq << 16) | (uint)payload.Length);
        payload.CopyTo(buf.AsSpan(HeaderSize));
        return buf;
    }

    /// <summary>Validates a reply exactly as FUN_0061fb60 does and returns its payload.</summary>
    public static byte[] ParseReply(ReadOnlySpan<byte> reply, int replyLength, ushort cmd, ushort sub, ushort seq)
    {
        if (replyLength < HeaderSize) throw new DcpException(DcpError.HeaderNotReceived, "dcp header not received");
        uint word0 = BinaryPrimitives.ReadUInt32LittleEndian(reply);
        ushort len = BinaryPrimitives.ReadUInt16LittleEndian(reply[4..]);
        ushort rseq = BinaryPrimitives.ReadUInt16LittleEndian(reply[6..]);
        uint status = BinaryPrimitives.ReadUInt32LittleEndian(reply[8..]);
        if (replyLength != len + HeaderSize) throw new DcpException(DcpError.LengthMismatch, $"reply length {replyLength} != {len}+16");
        if (word0 != Word0(cmd, sub)) throw new DcpException(DcpError.CommandMismatch, $"reply cmd 0x{word0:X8} != request");
        if (rseq != seq) throw new DcpException(DcpError.SequenceMismatch, $"reply seq {rseq} != {seq}");
        if (status != 0) throw new DcpException(DcpError.DeviceError, $"device returned DCP error 0x{status:X}") { DeviceStatus = status };
        return reply.Slice(HeaderSize, len).ToArray();
    }
}

public enum DcpError { HeaderNotReceived, LengthMismatch, CommandMismatch, SequenceMismatch, DeviceError, Transfer, Timeout, NotConnected }

public sealed class DcpException(DcpError kind, string message) : Exception(message)
{
    public DcpError Kind { get; } = kind;
    public uint DeviceStatus { get; init; }
}
