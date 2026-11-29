using System.Buffers.Binary;

namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Locates a contiguous transport prefix beginning with program tables and a self-contained HEVC IDR.</summary>
public static class HevcMpegTsStartup
{
    /// <summary>Gets the maximum number of existing queued bytes inspected for a usable join point.</summary>
    public const int MaximumPrefixBytes = 2 * 1024 * 1024;
    private const int MaximumTableDistance = 32 * 1024;

    /// <summary>Finds a verified start without assuming the broadcaster marks random access in the TS adaptation field.</summary>
    public static int? FindOffset(ReadOnlyMemory<byte> prefix, int videoPid)
    {
        var data = prefix.Span;
        var packetSize = MpegTsPacket.Size;
        var offset = MpegTsProgramTables.FindPacketOffset(data);
        var patOffset = -1;
        var pendingPat = -1;
        var mapPid = -1;
        var program = 0;
        var continuity = -1;
        var accessUnit = new AccessUnit();
        for (; offset + packetSize <= data.Length; offset += packetSize)
        {
            var packet = data.Slice(offset, packetSize);
            if (packet[0] != 0x47)
            {
                return null;
            }
            var pid = MpegTsPacket.GetPid(packet);
            var startsUnit = MpegTsPacket.StartsUnit(packet);
            var payload = MpegTsPacket.GetPayload(packet);
            if (pid == 0 && startsUnit)
            {
                patOffset = -1;
                pendingPat = MpegTsProgramTables.TryReadAssociation(payload, out program, out mapPid) ? offset : -1;
            }
            else if (pid == mapPid && startsUnit && pendingPat >= 0)
            {
                patOffset = DeclaresVideo(payload, program, videoPid) ? pendingPat : -1;
            }
            else if (pid == videoPid)
            {
                var sequence = packet[3] & 15;
                if ((packet[3] & 0x10) == 0)
                {
                    if ((packet[1] & 0x80) != 0 || (packet[3] & 0x20) != 0 && packet[4] > 0 && (packet[5] & 0x80) != 0)
                    {
                        continuity = -1;
                    }
                    continue;
                }
                var contiguous = continuity >= 0 && sequence == (continuity + 1 & 15) && !payload.IsEmpty &&
                    ((packet[3] & 0x20) == 0 || packet[4] == 0 || (packet[5] & 0x80) == 0);
                if (startsUnit)
                {
                    if (contiguous && accessUnit.IsComplete)
                    {
                        return accessUnit.Offset;
                    }
                    accessUnit = new AccessUnit();
                    if (patOffset >= 0 && offset - patOffset <= MaximumTableDistance)
                    {
                        accessUnit = new AccessUnit { Offset = patOffset, Active = true };
                        accessUnit.Observe(MpegTsPacket.GetPesData(payload));
                    }
                    // A replay must not include another video PES between the tables and the IDR.
                    patOffset = -1;
                    pendingPat = -1;
                }
                else if (contiguous)
                {
                    accessUnit.Observe(payload);
                }
                else
                {
                    accessUnit = new AccessUnit();
                }
                continuity = payload.IsEmpty ? -1 : sequence;
            }
        }
        return null;
    }

    private static bool DeclaresVideo(ReadOnlySpan<byte> payload, int program, int videoPid)
    {
        var section = MpegTsProgramTables.ReadSection(payload, 2);
        if (section.Length < 16 || BinaryPrimitives.ReadUInt16BigEndian(section[3..]) != program)
        {
            return false;
        }
        var end = section.Length - 4;
        var offset = 12 + (BinaryPrimitives.ReadUInt16BigEndian(section[10..]) & 0xfff);
        for (; offset + 5 <= end;)
        {
            var pid = BinaryPrimitives.ReadUInt16BigEndian(section[(offset + 1)..]) & 0x1fff;
            var next = offset + 5 + (BinaryPrimitives.ReadUInt16BigEndian(section[(offset + 3)..]) & 0xfff);
            if (next > end)
            {
                return false;
            }
            if (section[offset] == 0x24 && pid == videoPid)
            {
                return true;
            }
            offset = next;
        }
        return false;
    }

    private struct AccessUnit
    {
        private int _zeros;
        private int _headerBytes;
        private byte _header;
        private int _parameterSets;
        private bool _sliceHeader;

        /// <summary>Gets the offset of the transport tables preceding this access unit.</summary>
        public int Offset { get; init; }

        /// <summary>Gets or sets whether to inspect this candidate for an IDR.</summary>
        public bool Active { get; set; }

        /// <summary>Gets whether a first IDR slice appeared after the three in-band parameter sets.</summary>
        public bool IsComplete { get; private set; }

        /// <summary>Observes HEVC Annex B data across transport-packet boundaries.</summary>
        public void Observe(ReadOnlySpan<byte> data)
        {
            foreach (var value in data)
            {
                if (!Active)
                {
                    return;
                }
                if (_sliceHeader)
                {
                    IsComplete = (value & 0x80) != 0;
                    Active = false;
                    return;
                }
                if (_headerBytes == 2)
                {
                    _header = value;
                    _headerBytes--;
                }
                else if (_headerBytes == 1)
                {
                    _headerBytes = 0;
                    if ((_header & 0x81) != 0 || (value & 0xf8) != 0 || (value & 7) == 0)
                    {
                        Active = false;
                        return;
                    }
                    var type = (_header >> 1) & 63;
                    if (type is >= 32 and <= 34)
                    {
                        _parameterSets |= 1 << (type - 32);
                    }
                    else if (type < 32)
                    {
                        _sliceHeader = type is 19 or 20 && _parameterSets == 7;
                        Active = _sliceHeader;
                    }
                }
                else if (value == 1 && _zeros >= 2)
                {
                    _zeros = 0;
                    _headerBytes = 2;
                }
                else
                {
                    _zeros = value == 0 ? Math.Min(_zeros + 1, 2) : 0;
                }
            }
        }
    }
}
