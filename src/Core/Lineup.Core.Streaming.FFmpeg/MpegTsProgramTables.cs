using System.Buffers.Binary;

namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Validates the program inventory of a reserved MPEG-TS startup window.</summary>
public static class MpegTsProgramTables
{
    /// <summary>Finds the first PAT in a stable single-program window whose complete PMT declares exactly the expected elementary PIDs.</summary>
    public static int? FindMatchingProgramOffset(ReadOnlyMemory<byte> prefix, IReadOnlySet<int> expectedPids)
    {
        var data = prefix.Span;
        var firstPat = -1;
        var program = 0;
        var mapPid = -1;
        ReadOnlySpan<byte> matchedMap = [];
        for (var offset = FindPacketOffset(data); offset + MpegTsPacket.Size <= data.Length; offset += MpegTsPacket.Size)
        {
            var packet = data.Slice(offset, MpegTsPacket.Size);
            if (packet[0] != 0x47)
            {
                return null;
            }
            if (!MpegTsPacket.StartsUnit(packet))
            {
                continue;
            }
            var pid = MpegTsPacket.GetPid(packet);
            if (pid == 0)
            {
                if (!TryReadAssociation(MpegTsPacket.GetPayload(packet), out var nextProgram, out var nextMapPid) ||
                    firstPat >= 0 && (nextProgram != program || nextMapPid != mapPid))
                {
                    return null;
                }
                if (firstPat < 0)
                {
                    firstPat = offset;
                    program = nextProgram;
                    mapPid = nextMapPid;
                }
            }
            else if (pid == mapPid)
            {
                var section = ReadSection(MpegTsPacket.GetPayload(packet), 2);
                if (matchedMap.IsEmpty ? !MatchesProgramMap(section, program, expectedPids) : !section.SequenceEqual(matchedMap))
                {
                    return null;
                }
                matchedMap = section;
            }
        }
        return matchedMap.IsEmpty ? null : firstPat;
    }

    /// <summary>Finds the first of three consecutive packet sync bytes, or the end of the buffer.</summary>
    internal static int FindPacketOffset(ReadOnlySpan<byte> data)
    {
        var packetSize = MpegTsPacket.Size;
        for (var offset = 0; offset + 2 * packetSize < data.Length; offset++)
        {
            if (data[offset] == 0x47 && data[offset + packetSize] == 0x47 && data[offset + 2 * packetSize] == 0x47)
            {
                return offset;
            }
        }
        return data.Length;
    }

    /// <summary>Reads the only program and its PMT PID from a complete, current PAT.</summary>
    internal static bool TryReadAssociation(ReadOnlySpan<byte> payload, out int program, out int mapPid)
    {
        program = 0;
        mapPid = -1;
        var section = ReadSection(payload, 0);
        if (section.Length < 16 || (section.Length - 12) % 4 != 0)
        {
            return false;
        }
        for (var offset = 8; offset < section.Length - 4; offset += 4)
        {
            var number = BinaryPrimitives.ReadUInt16BigEndian(section[offset..]);
            if (number == 0)
            {
                continue;
            }
            if (program != 0)
            {
                return false;
            }
            program = number;
            mapPid = BinaryPrimitives.ReadUInt16BigEndian(section[(offset + 2)..]) & 0x1fff;
        }
        return mapPid is >= 0x20 and < 0x1fff;
    }

    /// <summary>Reads a complete, current, single-section PSI table contained in one packet.</summary>
    internal static ReadOnlySpan<byte> ReadSection(ReadOnlySpan<byte> payload, byte table)
    {
        if (payload.IsEmpty || payload[0] + 1 >= payload.Length)
        {
            return [];
        }
        var section = payload[(payload[0] + 1)..];
        if (section.Length < 8 || section[0] != table || (section[1] & 0x80) == 0 || (section[5] & 1) == 0 || section[6] != 0 || section[7] != 0)
        {
            return [];
        }
        var length = 3 + (BinaryPrimitives.ReadUInt16BigEndian(section[1..]) & 0xfff);
        return length >= 12 && length <= section.Length && !section[length..].ContainsAnyExcept((byte)0xff) &&
            MpegTsPacket.Crc(section[..length]) == 0 ? section[..length] : [];
    }

    private static bool MatchesProgramMap(ReadOnlySpan<byte> section, int program, IReadOnlySet<int> expectedPids)
    {
        if (section.Length < 16 || BinaryPrimitives.ReadUInt16BigEndian(section[3..]) != program)
        {
            return false;
        }
        var end = section.Length - 4;
        var offset = 12 + (BinaryPrimitives.ReadUInt16BigEndian(section[10..]) & 0xfff);
        var declaredPids = new HashSet<int>();
        while (offset + 5 <= end)
        {
            var pid = BinaryPrimitives.ReadUInt16BigEndian(section[(offset + 1)..]) & 0x1fff;
            if (!expectedPids.Contains(pid) || !declaredPids.Add(pid))
            {
                return false;
            }
            offset += 5 + (BinaryPrimitives.ReadUInt16BigEndian(section[(offset + 3)..]) & 0xfff);
        }
        return offset == end && declaredPids.Count == expectedPids.Count;
    }
}
