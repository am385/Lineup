using System.Buffers.Binary;
using Lineup.Core.Common.Streaming;
using Microsoft.Extensions.Logging;

namespace Lineup.Plugin.WebPlayer.FFmpeg;

/// <summary>Samples finalized CMAF fragments once per second, counting container bytes and mdat payload without reading or decoding media bodies.</summary>
public sealed class CmafBitRateSampler(string directory, ILogger logger, TimeProvider? timeProvider = null)
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly StreamBitRateSampler _rates = new(timeProvider, inspectTransportStream: false);
    private readonly HashSet<string> _observed = new(StringComparer.Ordinal);
    private long? _lastScan;
    private bool _available;

    /// <summary>Gets shared packaged-output rates; event timestamps prevent a UI refresh from counting old buffered fragments as new traffic.</summary>
    public StreamBitRateSnapshot? GetSnapshot()
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            if (_lastScan is { } last && _clock.GetElapsedTime(last, now) < TimeSpan.FromSeconds(1))
            {
                return _available ? _rates.GetSnapshot() : null;
            }
            _lastScan = now;
            _available = false;
            try
            {
                var present = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
                {
                    if (!TryGetRepresentation(file.Name, out var representation))
                    {
                        continue;
                    }
                    present.Add(file.Name);
                    if (_observed.Contains(file.Name))
                    {
                        continue;
                    }
                    var age = _clock.GetUtcNow() - file.LastWriteTimeUtc;
                    if (age > TimeSpan.FromSeconds(6))
                    {
                        _observed.Add(file.Name);
                        continue;
                    }
                    try
                    {
                        if (!TryReadPayloadLength(file.FullName, out var payload))
                        {
                            logger.LogDebug("CMAF fragment headers are incomplete; deferring its bitrate sample until finalized.");
                            continue;
                        }
                        _rates.ObserveContainer(file.Length, representation, file.Extension == ".m4s" ? payload : null, age < TimeSpan.Zero ? TimeSpan.Zero : age);
                        _observed.Add(file.Name);
                    }
                    catch (FileNotFoundException)
                    {
                        logger.LogDebug("A CMAF fragment expired before its bitrate sample was collected.");
                    }
                }
                _observed.IntersectWith(present);
                _available = true;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException exception)
            {
                logger.LogWarning(exception, "Unable to sample packaged CMAF bitrate.");
                return null;
            }
            catch (UnauthorizedAccessException exception)
            {
                logger.LogWarning(exception, "Unable to read packaged CMAF bitrate.");
                return null;
            }
            return _rates.GetSnapshot();
        }
    }

    private static bool TryGetRepresentation(string name, out int representation)
    {
        representation = 0;
        var parts = name.Split('-');
        return parts.Length == 2 && parts[0] == "init" && parts[1].EndsWith(".mp4", StringComparison.Ordinal) &&
                int.TryParse(parts[1].AsSpan(0, parts[1].Length - 4), out representation) && representation >= 0 ||
            parts.Length == 3 && parts[0] == "chunk" && parts[2].EndsWith(".m4s", StringComparison.Ordinal) &&
                int.TryParse(parts[1], out representation) && representation >= 0;
    }

    private static bool TryReadPayloadLength(string path, out long payload)
    {
        payload = 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        if (stream.Length < 8)
        {
            return false;
        }
        Span<byte> header = stackalloc byte[16];
        while (stream.Position < stream.Length)
        {
            if (stream.Read(header[..8]) != 8)
            {
                return false;
            }
            var size = (long)BinaryPrimitives.ReadUInt32BigEndian(header);
            var headerSize = 8;
            var media = header.Slice(4, 4).SequenceEqual("mdat"u8);
            if (size == 1)
            {
                if (stream.Read(header[8..]) != 8)
                {
                    return false;
                }
                var extended = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
                if (extended > long.MaxValue)
                {
                    return false;
                }
                size = (long)extended;
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = stream.Length - stream.Position + headerSize;
            }
            if (size < headerSize || size - headerSize > stream.Length - stream.Position)
            {
                return false;
            }
            if (media)
            {
                payload += size - headerSize;
            }
            stream.Seek(size - headerSize, SeekOrigin.Current);
        }
        return true;
    }
}
