using System.Buffers.Binary;
using Lineup.Plugin.WebPlayer.FFmpeg;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Lineup.Plugin.WebPlayer.Tests;

/// <summary>Verifies packaged rates include container overhead, exclude headers from track payload, and remain independent of viewers.</summary>
public sealed class CmafBitRateSamplerTests
{
    /// <summary>Verifies fragment representation IDs, extended box headers, rolling averages and repeated-viewer reads.</summary>
    [Fact]
    public void GetSnapshot_FinalizedFragments_CountsOnceWithCorrectTrackPayload()
    {
        // Arrange
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "bitrate-artifacts", Guid.NewGuid().ToString("N")));
        var clock = new FakeTimeProvider();
        var sampler = new CmafBitRateSampler(directory.FullName, NullLogger.Instance, clock);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var video = Box("moof", new byte[12]).Concat(Box("mdat", new byte[100])).ToArray();
            var audio = new byte[16 + 20];
            BinaryPrimitives.WriteUInt32BigEndian(audio, 1);
            "mdat"u8.CopyTo(audio.AsSpan(4));
            BinaryPrimitives.WriteUInt64BigEndian(audio.AsSpan(8), (ulong)audio.Length);
            Write("chunk-0-00001.m4s", video);
            Write("chunk-2-00001.m4s", audio);
            Write("init-0.mp4", Box("ftyp", new byte[12]));
            Write("chunk-0-00002.m4s.tmp", new byte[10_000]);
            Write("master.m3u8", new byte[10_000]);

            // Act
            _ = sampler.GetSnapshot();
            clock.Advance(TimeSpan.FromSeconds(1));
            var first = sampler.GetSnapshot();
            var secondViewer = sampler.GetSnapshot();
            clock.Advance(TimeSpan.FromSeconds(5));
            var idle = sampler.GetSnapshot();

            // Assert
            Assert.Equal((video.Length + audio.Length + 20) * 8 / 2, first!.BitsPerSecond);
            Assert.Equal(100 * 8 / 2, first.Tracks[0]);
            Assert.Equal(20 * 8 / 2, first.Tracks[2]);
            Assert.Null(first.PacketsPerSecond);
            Assert.Same(first, secondViewer);
            Assert.Equal(0, idle!.BitsPerSecond);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        void Write(string name, byte[] contents)
        {
            var path = Path.Combine(directory.FullName, name);
            File.WriteAllBytes(path, contents);
            File.SetLastWriteTimeUtc(path, clock.GetUtcNow().UtcDateTime);
        }
    }

    /// <summary>Verifies a delayed first UI inspection counts recent production, not an entire buffered presentation.</summary>
    [Fact]
    public void GetSnapshot_DelayedInspection_DoesNotCountOldFragments()
    {
        // Arrange
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "bitrate-artifacts", Guid.NewGuid().ToString("N")));
        var clock = new FakeTimeProvider();
        var sampler = new CmafBitRateSampler(directory.FullName, NullLogger.Instance, clock);
        try
        {
            var old = Path.Combine(directory.FullName, "chunk-0-00001.m4s");
            File.WriteAllBytes(old, Box("mdat", new byte[10_000]));
            File.SetLastWriteTimeUtc(old, clock.GetUtcNow().UtcDateTime);
            clock.Advance(TimeSpan.FromSeconds(20));
            var recent = Path.Combine(directory.FullName, "chunk-0-00002.m4s");
            File.WriteAllBytes(recent, Box("mdat", new byte[100]));
            File.SetLastWriteTimeUtc(recent, clock.GetUtcNow().UtcDateTime.AddSeconds(-1));

            // Act
            var rate = sampler.GetSnapshot();

            // Assert
            Assert.Equal(108 * 8 / 5, rate!.BitsPerSecond);
            Assert.Equal(100 * 8 / 5, rate.Tracks[0]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Verifies incomplete final-name files are retried instead of cached as zero or partial media.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void GetSnapshot_IncompleteFragment_RetriesAfterPublicationCompletes(int initialLength)
    {
        // Arrange
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "bitrate-artifacts", Guid.NewGuid().ToString("N")));
        var clock = new FakeTimeProvider();
        var sampler = new CmafBitRateSampler(directory.FullName, NullLogger.Instance, clock);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var file = Path.Combine(directory.FullName, "chunk-0-00001.m4s");
            File.WriteAllBytes(file, new byte[initialLength]);
            File.SetLastWriteTimeUtc(file, clock.GetUtcNow().UtcDateTime);

            // Act
            var incomplete = sampler.GetSnapshot();
            clock.Advance(TimeSpan.FromSeconds(1));
            File.WriteAllBytes(file, Box("mdat", new byte[100]));
            File.SetLastWriteTimeUtc(file, clock.GetUtcNow().UtcDateTime);
            _ = sampler.GetSnapshot();
            clock.Advance(TimeSpan.FromSeconds(1));
            var complete = sampler.GetSnapshot();

            // Assert
            Assert.Equal(0, incomplete!.BitsPerSecond);
            Assert.Empty(incomplete.Tracks);
            Assert.Equal(108 * 8 / 3, complete!.BitsPerSecond);
            Assert.Equal(100 * 8 / 3, complete.Tracks[0]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Verifies repeated viewers cannot receive a stale successful sample after the output directory disappears.</summary>
    [Fact]
    public void GetSnapshot_RemovedDirectory_RemainsUnavailableBetweenScans()
    {
        // Arrange
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "bitrate-artifacts", Guid.NewGuid().ToString("N")));
        var clock = new FakeTimeProvider();
        var sampler = new CmafBitRateSampler(directory.FullName, NullLogger.Instance, clock);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            _ = sampler.GetSnapshot();
            directory.Delete(recursive: true);
            clock.Advance(TimeSpan.FromSeconds(1));

            // Act
            var firstViewer = sampler.GetSnapshot();
            var secondViewer = sampler.GetSnapshot();

            // Assert
            Assert.Null(firstViewer);
            Assert.Null(secondViewer);
        }
        finally
        {
            if (Directory.Exists(directory.FullName))
            {
                directory.Delete(recursive: true);
            }
        }
    }

    private static byte[] Box(string type, byte[] contents)
    {
        var bytes = new byte[8 + contents.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)bytes.Length);
        System.Text.Encoding.ASCII.GetBytes(type, bytes.AsSpan(4, 4));
        contents.CopyTo(bytes, 8);
        return bytes;
    }
}
