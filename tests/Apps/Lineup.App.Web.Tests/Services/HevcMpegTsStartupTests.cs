using Xunit;

namespace Lineup.App.Web.Tests.Services;

/// <summary>Verifies the sender replays only contiguous transport beginning at a self-contained HEVC IDR.</summary>
public sealed class HevcMpegTsStartupTests
{
    /// <summary>Verifies the sender trusts the complete transport program, not just audio present in the probe window.</summary>
    [Theory]
    [InlineData("complete", true)]
    [InlineData("late-audio", false)]
    [InlineData("changed-map", false)]
    [InlineData("bad-crc", false)]
    [InlineData("missing-map", false)]
    public void FindMatchingProgramOffset_RequiresTheEntireStableProgram(string scenario, bool eligible)
    {
        // Arrange
        const int videoPid = 0x31;
        const int audioPid = 0x32;
        const int secondAudioPid = 0x33;
        var pat = Packet(0, 0, true, [0, .. Convert.FromHexString("00B00D0001C100000001F0002AB104B2")]);
        var map = CreateProgramMap(scenario == "late-audio");
        if (scenario == "bad-crc")
        {
            map[^1] ^= 0x80;
        }
        var lead = Packet(0x1fff, 0, false, [0x55]);
        // No PES from the second audio PID is present in any of these probe windows.
        var audio = Packet(audioPid, 0, true, [0, 0, 1, 0xc0, 0, 0, 0x80, 0, 0, 0x55]);
        var firstMap = scenario == "missing-map" ? lead : Packet(0x1000, 0, true, map);
        var lastMap = scenario == "changed-map" ? Packet(0x1000, 1, true, CreateProgramMap(true)) : lead;
        byte[] prefix = [0x55, .. lead, .. pat, .. firstMap, .. audio, .. lastMap];

        // Act
        var offset = MpegTsProgramTables.FindMatchingProgramOffset(prefix, new HashSet<int> { videoPid, audioPid });
        var offsetWithBothTracks = MpegTsProgramTables.FindMatchingProgramOffset(prefix, new HashSet<int> { videoPid, audioPid, secondAudioPid });

        // Assert
        Assert.Equal(eligible ? lead.Length + 1 : (int?)null, offset);
        Assert.Equal(scenario == "late-audio" ? lead.Length + 1 : (int?)null, offsetWithBothTracks);
    }

    /// <summary>Checks table identity, in-band parameter sets and complete IDR continuity, even below the FFmpeg byte cap.</summary>
    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, true, true, true, true)]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, true, false, true, true)]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, true, true, true, false)]
    public void FindOffset_RequiresRecentTablesAndACompleteIdr(bool validMap, bool hasSps, bool idr, bool contiguous, bool completePes)
    {
        // Arrange
        const int videoPid = 0x31;
        const int junkBytes = 17;
        byte[] association = [0, .. Convert.FromHexString("00B00D0001C100000001F0002AB104B2")];
        byte[] map = [0, .. Convert.FromHexString("02B0120001C10000E031F00024E031F0008F238301")];
        if (!validMap)
        {
            map[^1] ^= 0x80;
        }
        byte[] initialPes = [0, 0, 1, 0xe0, 0, 0, 0x80, 0, 0, 0, 0, 1, 64, 1, 0x55, 0, 0, 1, hasSps ? (byte)66 : (byte)78, 1, 0x55, 0, 0, 1, 68, 1, 0x55, 0, 0];
        var lead = Packet(0x1fff, 0, false, [0x55]);
        var pat = Packet(0, 0, true, association);
        var pmt = Packet(0x1000, 0, true, map);
        var pesStart = Packet(videoPid, 0, true, initialPes);
        var pesEnd = Packet(videoPid, contiguous ? 1 : 7, false, [1, idr ? (byte)38 : (byte)42, 1, 0x80, 0x55]);
        var nextPes = Packet(videoPid, 2, true, initialPes);
        var bytes = new byte[9400];
        var offset = junkBytes;
        foreach (var packet in new[] { lead, pat, pmt, pesStart, pesEnd, completePes ? nextPes : lead })
        {
            packet.CopyTo(bytes, offset);
            offset += packet.Length;
        }
        for (; offset + lead.Length <= bytes.Length; offset += lead.Length)
        {
            lead.CopyTo(bytes, offset);
        }

        // Act
        var start = HevcMpegTsStartup.FindOffset(bytes, videoPid);

        // Assert
        Assert.Equal(validMap && hasSps && idr && contiguous && completePes ? junkBytes + lead.Length : (int?)null, start);
    }

    private static byte[] CreateProgramMap(bool secondAudio) =>
        [0, .. Convert.FromHexString(secondAudio ? "02B01C0001C10000E031F00024E031F0000FE032F0000FE033F000E7ED4C82" : "02B0170001C10000E031F00024E031F0000FE032F000142EC6BE")];

    private static byte[] Packet(int pid, int continuity, bool startsUnit, ReadOnlySpan<byte> payload)
    {
        var bytes = new byte[188];
        bytes.AsSpan().Fill(0xff);
        bytes[0] = 0x47;
        bytes[1] = (byte)((startsUnit ? 0x40 : 0) | pid >> 8);
        bytes[2] = (byte)pid;
        bytes[3] = (byte)(0x30 | continuity);
        bytes[4] = (byte)(183 - payload.Length);
        bytes[5] = 0;
        payload.CopyTo(bytes.AsSpan(188 - payload.Length));
        return bytes;
    }
}
