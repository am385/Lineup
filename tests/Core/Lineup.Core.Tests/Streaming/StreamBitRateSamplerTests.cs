using Lineup.Core.Common.Streaming;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Lineup.Core.Tests.Streaming;

/// <summary>Verifies rolling container and elementary-payload rates independently of source bitrate metadata.</summary>
public sealed class StreamBitRateSamplerTests
{
    /// <summary>Verifies split reads, split PES headers, adaptation stuffing, multiple tracks and null packets do not inflate elementary rates.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(187)]
    [InlineData(4096)]
    public void Observe_SplitTransportAndPesHeaders_CountsActualPayload(int readSize)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sampler = new StreamBitRateSampler(clock);
        var video = Pes(0xe0, 31, 12);
        var audio = Pes(0xc0, 7, 0);
        var bytes = Packet(0x101, true, video[..5])
            .Concat(Packet(0x101, false, video[5..]))
            .Concat(Packet(0x102, true, audio.Concat(new byte[20]).ToArray()))
            .Concat(Packet(0x1fff, false, new byte[184])).ToArray();

        // Act
        for (var offset = 0; offset < bytes.Length; offset += readSize)
        {
            sampler.Observe(bytes.AsSpan(offset, Math.Min(readSize, bytes.Length - offset)));
        }
        var warmup = sampler.GetSnapshot();
        clock.Advance(TimeSpan.FromSeconds(1));
        var rates = sampler.GetSnapshot();

        // Assert
        Assert.Null(warmup);
        Assert.NotNull(rates);
        Assert.Equal(4 * 188 * 8, rates.BitsPerSecond);
        Assert.Equal(4, rates.PacketsPerSecond);
        Assert.Equal(31 * 8, rates.Tracks[0x101]);
        Assert.Equal(7 * 8, rates.Tracks[0x102]);
        Assert.Equal(2, rates.Tracks.Count);
        Assert.True(rates.BitsPerSecond > rates.Tracks.Values.Sum());
        Assert.Same(rates, sampler.GetSnapshot());
    }

    /// <summary>Verifies rolling expiration, a stalled producer and a fresh activation do not retain lifetime averages or stale traffic.</summary>
    [Fact]
    public void GetSnapshot_WindowExpiresAndNewActivationWarmsUp()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sampler = new StreamBitRateSampler(clock, inspectTransportStream: false);

        // Act
        for (var second = 0; second < 8; second++)
        {
            sampler.Observe(new byte[1_000]);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        var active = sampler.GetSnapshot();
        clock.Advance(TimeSpan.FromSeconds(3));
        var draining = sampler.GetSnapshot();
        clock.Advance(TimeSpan.FromSeconds(2));
        var stopped = sampler.GetSnapshot();
        var replacement = new StreamBitRateSampler(clock).GetSnapshot();

        // Assert
        Assert.Equal(8_000, active!.BitsPerSecond);
        Assert.Equal(3_200, draining!.BitsPerSecond);
        Assert.Equal(0, stopped!.BitsPerSecond);
        Assert.Null(active.PacketsPerSecond);
        Assert.Null(replacement);
    }

    /// <summary>Verifies encrypted or invalid transport packets remain part of the total without publishing fabricated elementary rates.</summary>
    [Fact]
    public void Observe_ScrambledAndInvalidMedia_OnlyCountsContainer()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sampler = new StreamBitRateSampler(clock);
        var scrambled = Packet(0x100, true, Pes(0xe0, 20, 0));
        scrambled[3] |= 0x80;
        var invalid = Packet(0x101, true, new byte[20]);

        // Act
        sampler.Observe(scrambled.Concat(invalid).ToArray());
        clock.Advance(TimeSpan.FromSeconds(1));
        var rate = sampler.GetSnapshot();

        // Assert
        Assert.Equal(2 * 188 * 8, rate!.BitsPerSecond);
        Assert.Equal(2, rate.PacketsPerSecond);
        Assert.Empty(rate.Tracks);
    }

    /// <summary>Verifies late inspection uses fragment event time rather than making buffered media appear to be a new traffic burst.</summary>
    [Fact]
    public void ObserveContainer_LateEvents_ArePlacedInTheirActualWindow()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sampler = new StreamBitRateSampler(clock, inspectTransportStream: false);
        clock.Advance(TimeSpan.FromSeconds(10));

        // Act
        sampler.ObserveContainer(1_000, 2, 800, TimeSpan.FromSeconds(2));
        sampler.ObserveContainer(9_000, 2, 8_000, TimeSpan.FromSeconds(8));
        var rate = sampler.GetSnapshot();

        // Assert
        Assert.Equal(1_600, rate!.BitsPerSecond);
        Assert.Equal(1_280, rate.Tracks[2]);
        Assert.Null(rate.PacketsPerSecond);
    }

    private static byte[] Pes(byte streamId, int payloadBytes, int optionalHeaderBytes)
    {
        var bytes = new byte[9 + optionalHeaderBytes + payloadBytes];
        bytes[2] = 1;
        bytes[3] = streamId;
        var length = 3 + optionalHeaderBytes + payloadBytes;
        bytes[4] = (byte)(length >> 8);
        bytes[5] = (byte)length;
        bytes[6] = 0x80;
        bytes[8] = (byte)optionalHeaderBytes;
        bytes.AsSpan(9 + optionalHeaderBytes).Fill(0x55);
        return bytes;
    }

    private static byte[] Packet(int pid, bool starts, byte[] payload)
    {
        var packet = new byte[188];
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) | (starts ? 0x40 : 0));
        packet[2] = (byte)pid;
        packet[3] = payload.Length == 184 ? (byte)0x10 : (byte)0x30;
        var offset = 4;
        if (payload.Length != 184)
        {
            packet[4] = (byte)(183 - payload.Length);
            offset = 5 + packet[4];
        }
        payload.CopyTo(packet, offset);
        return packet;
    }
}
