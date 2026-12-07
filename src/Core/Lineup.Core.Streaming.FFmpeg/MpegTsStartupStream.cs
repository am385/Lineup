using System.Buffers;

namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Retains the FFmpeg output prefix until all required elementary streams have emitted media.</summary>
internal sealed class MpegTsStartupStream(Stream input, ReadOnlyMemory<byte> prefix) : Stream
{
    private const int FirstOutputPid = 0x100;
    private ReadOnlyMemory<byte> _prefix = prefix;

    /// <summary>Verifies a bounded prefix and returns it unmodified ahead of the remaining process output.</summary>
    internal static async Task<Stream> VerifyAsync(Stream output, int trackCount, CancellationToken cancellationToken, Func<ReadOnlyMemory<byte>, bool>? validatePrefix = null)
    {
        const int maximumBytes = MpegTsPacket.Size * 4096;
        var buffer = ArrayPool<byte>.Shared.Rent(maximumBytes);
        try
        {
            var seen = new bool[trackCount];
            var remaining = trackCount;
            var received = 0;
            var inspected = 0;
            while (received < maximumBytes)
            {
                var count = await output.ReadAsync(buffer.AsMemory(received, Math.Min(16 * 1024, maximumBytes - received)), cancellationToken);
                if (count == 0)
                {
                    break;
                }
                received += count;
                while (inspected + MpegTsPacket.Size <= received)
                {
                    var packet = buffer.AsSpan(inspected, MpegTsPacket.Size);
                    inspected += MpegTsPacket.Size;
                    if (packet[0] != 0x47 || (packet[1] & 0x80) != 0)
                    {
                        throw new InvalidDataException("FFmpeg produced an invalid MPEG-TS packet during startup.");
                    }
                    var index = MpegTsPacket.GetPid(packet) - FirstOutputPid;
                    if ((uint)index < (uint)trackCount && !seen[index] && StartsMedia(packet, requireRandomAccess: index == 0))
                    {
                        seen[index] = true;
                        remaining--;
                    }
                    if (remaining == 0 && (validatePrefix?.Invoke(buffer.AsMemory(0, inspected)) ?? true))
                    {
                        return new MpegTsStartupStream(output, buffer.AsSpan(0, received).ToArray());
                    }
                }
            }
            throw new InvalidDataException($"FFmpeg startup output did not contain media for {remaining} of {trackCount} expected tracks.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool StartsMedia(ReadOnlySpan<byte> packet, bool requireRandomAccess)
    {
        if (!MpegTsPacket.StartsUnit(packet))
        {
            return false;
        }
        var hasAdaptation = (packet[3] & 0x20) != 0;
        if (requireRandomAccess && (!hasAdaptation || packet[4] == 0 || (packet[5] & 0x40) == 0))
        {
            return false;
        }
        return !MpegTsPacket.GetPesData(MpegTsPacket.GetPayload(packet)).IsEmpty;
    }

    /// <inheritdoc />
    public override bool CanRead => input.CanRead;
    /// <inheritdoc />
    public override bool CanSeek => false;
    /// <inheritdoc />
    public override bool CanWrite => false;
    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();
    /// <inheritdoc />
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) =>
        _prefix.IsEmpty ? input.Read(buffer, offset, count) : ReadPrefix(buffer.AsMemory(offset, count));
    /// <inheritdoc />
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _prefix.IsEmpty ? input.ReadAsync(buffer, cancellationToken) : ValueTask.FromResult(ReadPrefix(buffer));
    }

    private int ReadPrefix(Memory<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _prefix.Length);
        _prefix[..count].CopyTo(buffer);
        _prefix = count == _prefix.Length ? default : _prefix[count..];
        return count;
    }

    /// <inheritdoc />
    public override void Flush() => throw new NotSupportedException();
    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
