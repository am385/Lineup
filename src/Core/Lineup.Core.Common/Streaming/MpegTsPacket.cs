namespace Lineup.Core.Common.Streaming;

/// <summary>Reads common headers of aligned 188-byte MPEG transport packets.</summary>
public static class MpegTsPacket
{
    /// <summary>Gets the length of one MPEG transport packet.</summary>
    public const int Size = 188;

    /// <summary>Gets the packet's elementary or table PID.</summary>
    public static int GetPid(ReadOnlySpan<byte> packet) => (packet[1] & 0x1f) << 8 | packet[2];

    /// <summary>Gets whether this packet begins a payload unit.</summary>
    public static bool StartsUnit(ReadOnlySpan<byte> packet) => (packet[1] & 0x40) != 0;

    /// <summary>Gets the payload, excluding adaptation fields, or an empty span for unusable packets.</summary>
    public static ReadOnlySpan<byte> GetPayload(ReadOnlySpan<byte> packet)
    {
        if (packet[0] != 0x47 || (packet[1] & 0x80) != 0 || (packet[3] & 0xd0) != 0x10)
        {
            return [];
        }
        var offset = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
        return offset < packet.Length ? packet[offset..] : [];
    }

    /// <summary>Gets the elementary data at a video or audio PES start, excluding its optional header.</summary>
    public static ReadOnlySpan<byte> GetPesData(ReadOnlySpan<byte> payload) =>
        payload.Length > 9 && payload[0] == 0 && payload[1] == 0 && payload[2] == 1 && (payload[6] & 0xc0) == 0x80 && 9 + payload[8] < payload.Length
            ? payload[(9 + payload[8])..] : [];

    /// <summary>Computes the MPEG-2 CRC of a program-specific information section.</summary>
    public static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc << 1) ^ ((crc & 0x80000000) != 0 ? 0x04c11db7u : 0);
            }
        }
        return crc;
    }
}
