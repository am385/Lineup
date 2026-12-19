using System.Diagnostics;

namespace Lineup.Core.Streaming.FFmpeg;

/// <summary>Owns one FFmpeg acquisition process whose standard output is verified MPEG-TS, without publishing credential-bearing stderr.</summary>
internal sealed class MpegTsProcessLease : Stream, IMediaStreamLease
{
    private readonly Process _process;
    private readonly Task<string> _errors;
    private readonly Func<ReadOnlyMemory<byte>, bool>? _validatePrefix;
    private readonly string _unusableMessage;
    private readonly Func<string, string> _describeTerminal;
    private Stream _output;
    private int _disposed;

    /// <summary>Starts draining stderr immediately so the process cannot block on a full diagnostic pipe.</summary>
    /// <param name="process">The owned acquisition process.</param>
    /// <param name="validatePrefix">Optional additional startup-prefix validation.</param>
    /// <param name="unusableMessage">Safe failure message used when startup output is not usable MPEG-TS.</param>
    /// <param name="describeTerminal">Maps retained stderr to a safe terminal message that never repeats source URLs.</param>
    public MpegTsProcessLease(Process process, Func<ReadOnlyMemory<byte>, bool>? validatePrefix, string unusableMessage, Func<string, string> describeTerminal)
    {
        _process = process;
        _validatePrefix = validatePrefix;
        _unusableMessage = unusableMessage;
        _describeTerminal = describeTerminal;
        _output = process.StandardOutput.BaseStream;
        _errors = MediaProcessDiagnostics.ReadTailAsync(process.StandardError);
    }

    /// <inheritdoc />
    public Stream Stream => this;
    /// <inheritdoc />
    public string ContentType => "video/mp2t";
    /// <inheritdoc />
    public IReadOnlyList<string> ResourceIds => OwnedMediaProcess.GetResourceIds(_process);

    /// <summary>Requires random-access media on the first output track, retaining the validated prefix.</summary>
    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        try
        {
            _output = await MpegTsStartupStream.VerifyAsync(_output, 1, cancellationToken, _validatePrefix);
        }
        catch (InvalidDataException)
        {
            if (_process.HasExited)
            {
                await ThrowTerminalAsync(cancellationToken);
            }
            throw new MediaProcessException(_unusableMessage);
        }
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
            await _process.WaitForExitAsync(CancellationToken.None);
            await MediaProcessAdmission.WaitForReleaseAsync(_process);
            await _errors;
        }
        finally
        {
            _process.Dispose();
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
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (buffer.IsEmpty)
        {
            return 0;
        }
        var read = await _output.ReadAsync(buffer, cancellationToken);
        if (read == 0)
        {
            await ThrowTerminalAsync(cancellationToken);
        }
        return read;
    }

    private async Task ThrowTerminalAsync(CancellationToken cancellationToken)
    {
        await _process.WaitForExitAsync(cancellationToken);
        var errors = await _errors.WaitAsync(cancellationToken);
        throw new MediaProcessException(_process.ExitCode, _describeTerminal(errors));
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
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
    public override void Flush() => throw new NotSupportedException();
    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
