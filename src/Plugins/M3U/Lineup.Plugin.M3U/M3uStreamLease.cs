using Lineup.Core.Common.Streaming;
using Lineup.Core.Extensibility.Streaming;
using Lineup.Core.Streaming.FFmpeg;

namespace Lineup.Plugin.M3U;

/// <summary>Exposes one M3U acquisition as a read-only physical lease that replays any sniffed prefix and releases its stream slot once.</summary>
/// <param name="source">The readable source after the prefix.</param>
/// <param name="prefix">Bytes already read from <paramref name="source"/> that must be delivered first.</param>
/// <param name="contentType">The media content type.</param>
/// <param name="resourceIds">Owned media-process identities.</param>
/// <param name="owner">The resource owning <paramref name="source"/>.</param>
/// <param name="release">Releases the device stream slot.</param>
/// <param name="failed">Marks the stream slot failed.</param>
internal sealed class M3uStreamLease(Stream source, ReadOnlyMemory<byte> prefix, string? contentType, IReadOnlyList<string> resourceIds, object owner, Action release, Action failed)
    : Stream, IPhysicalStreamLease
{
    private ReadOnlyMemory<byte> _prefix = prefix;
    private int _disposed;

    /// <inheritdoc />
    public Stream Stream => this;

    /// <inheritdoc />
    public string? ContentType => contentType;

    /// <inheritdoc />
    public IReadOnlyList<string> ResourceIds => resourceIds;

    /// <inheritdoc />
    public VideoEncodingSnapshot? VideoEncoding => (owner as IMediaStreamLease)?.VideoEncoding;

    /// <inheritdoc />
    public StreamProcessingSnapshot? Processing => (owner as IMediaStreamLease)?.Processing;

    /// <inheritdoc />
    public override bool CanRead => Volatile.Read(ref _disposed) == 0;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_prefix.IsEmpty)
        {
            var count = Math.Min(buffer.Length, _prefix.Length);
            _prefix[..count].CopyTo(buffer);
            _prefix = _prefix[count..];
            return count;
        }
        try
        {
            return await source.ReadAsync(buffer, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or MediaProcessException)
        {
            failed();
            throw new IOException("The M3U stream connection failed.", exception);
        }
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            if (!ReferenceEquals(source, owner))
            {
                await source.DisposeAsync();
            }
            switch (owner)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync();
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
        finally
        {
            release();
            GC.SuppressFinalize(this);
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
