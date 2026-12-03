using System.Collections.ObjectModel;

namespace Lineup.Core.Common.Streaming;

/// <summary>Reports a five-second rolling producer rate, including container overhead in the total and excluding it from track payload rates.</summary>
/// <param name="BitsPerSecond">Bytes observed at this producer, converted to bits per second.</param>
/// <param name="PacketsPerSecond">MPEG-TS packets per second, or null for a non-TS producer.</param>
/// <param name="Tracks">Payload bitrates keyed by transport PID or packaged representation identifier.</param>
public sealed record StreamBitRateSnapshot(long BitsPerSecond, int? PacketsPerSecond, IReadOnlyDictionary<int, long> Tracks);

/// <summary>Counts producer bytes and optionally MPEG-TS elementary payload without decoding or retaining media.</summary>
public sealed class StreamBitRateSampler(TimeProvider? timeProvider = null, bool inspectTransportStream = true)
{
    private const int BucketCount = 6;
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly long _started = (timeProvider ?? TimeProvider.System).GetTimestamp();
    private readonly long[] _seconds = Enumerable.Repeat(-1L, BucketCount).ToArray();
    private readonly long[] _bytes = new long[BucketCount];
    private readonly long[] _packets = new long[BucketCount];
    private readonly Dictionary<int, PayloadCounter> _tracks = [];
    private readonly byte[] _partialPacket = new byte[MpegTsPacket.Size];
    private int _partialCount;
    private long _snapshotSecond = -1;
    private StreamBitRateSnapshot? _snapshot;

    /// <summary>Observes bytes once at the producer, before any consumer fan-out.</summary>
    public void Observe(ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            var slot = PrepareBucket();
            _bytes[slot] += bytes.Length;
            if (!inspectTransportStream)
            {
                return;
            }
            if (_partialCount != 0)
            {
                var copied = Math.Min(bytes.Length, MpegTsPacket.Size - _partialCount);
                bytes[..copied].CopyTo(_partialPacket.AsSpan(_partialCount));
                bytes = bytes[copied..];
                _partialCount += copied;
                if (_partialCount < MpegTsPacket.Size)
                {
                    return;
                }
                ObservePacket(_partialPacket, slot);
                _partialCount = 0;
            }
            while (!bytes.IsEmpty)
            {
                if (bytes[0] != 0x47)
                {
                    var sync = bytes.IndexOf((byte)0x47);
                    if (sync < 0)
                    {
                        return;
                    }
                    bytes = bytes[sync..];
                }
                if (bytes.Length < MpegTsPacket.Size)
                {
                    bytes.CopyTo(_partialPacket);
                    _partialCount = bytes.Length;
                    return;
                }
                ObservePacket(bytes[..MpegTsPacket.Size], slot);
                bytes = bytes[MpegTsPacket.Size..];
            }
        }
    }

    /// <summary>Adds packaged container and elementary payload byte deltas without reading their media bodies.</summary>
    public void ObserveContainer(long bytes, int representationId, long? payloadBytes, TimeSpan age = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (payloadBytes is { } payload)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(payload);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(payload, bytes);
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(age, TimeSpan.Zero);
        lock (_gate)
        {
            var elapsed = _clock.GetElapsedTime(_started, _clock.GetTimestamp()).TotalSeconds;
            var second = (long)Math.Floor(elapsed - age.TotalSeconds);
            if (second < 0 || second < (long)elapsed - 5)
            {
                return;
            }
            var slot = PrepareBucket(second);
            _bytes[slot] += bytes;
            if (payloadBytes is { } count)
            {
                if (!_tracks.TryGetValue(representationId, out var track))
                {
                    _tracks.Add(representationId, track = new());
                }
                track.IsMedia = true;
                track.Bytes[slot] += count;
            }
            _snapshotSecond = -1;
        }
    }

    /// <summary>Returns completed one-second buckets over at most five seconds; null until the first second completes.</summary>
    public StreamBitRateSnapshot? GetSnapshot()
    {
        lock (_gate)
        {
            var second = GetSecond();
            if (second < 1)
            {
                return null;
            }
            if (_snapshotSecond == second)
            {
                return _snapshot;
            }
            var first = Math.Max(0, second - 5);
            var duration = second - first;
            long Sum(long[] buckets)
            {
                long total = 0;
                for (var index = 0; index < BucketCount; index++)
                {
                    if (_seconds[index] >= first && _seconds[index] < second)
                    {
                        total += buckets[index];
                    }
                }
                return total;
            }
            var tracks = _tracks.Where(pair => pair.Value.IsMedia).ToDictionary(pair => pair.Key, pair => Sum(pair.Value.Bytes) * 8 / duration);
            _snapshot = new(Sum(_bytes) * 8 / duration, inspectTransportStream ? (int)Math.Min(int.MaxValue, Sum(_packets) / duration) : null,
                new ReadOnlyDictionary<int, long>(tracks));
            _snapshotSecond = second;
            return _snapshot;
        }
    }

    private long GetSecond() => (long)_clock.GetElapsedTime(_started, _clock.GetTimestamp()).TotalSeconds;

    private int PrepareBucket() => PrepareBucket(GetSecond());

    private int PrepareBucket(long second)
    {
        var slot = (int)(second % BucketCount);
        if (_seconds[slot] != second)
        {
            _seconds[slot] = second;
            _bytes[slot] = 0;
            _packets[slot] = 0;
            foreach (var track in _tracks.Values)
            {
                track.Bytes[slot] = 0;
            }
        }
        return slot;
    }

    private void ObservePacket(ReadOnlySpan<byte> packet, int slot)
    {
        if (packet[0] != 0x47)
        {
            return;
        }
        _packets[slot]++;
        var pid = MpegTsPacket.GetPid(packet);
        var payload = MpegTsPacket.GetPayload(packet);
        if (pid is 0 or 0x1fff || payload.IsEmpty)
        {
            return;
        }
        var starts = MpegTsPacket.StartsUnit(packet);
        if (!_tracks.TryGetValue(pid, out var counter))
        {
            if (!starts || payload[0] != 0)
            {
                return;
            }
            _tracks.Add(pid, counter = new());
        }
        counter.Observe(payload, starts, slot);
    }

    private sealed class PayloadCounter
    {
        private readonly byte[] _header = new byte[9];
        private int _headerCount;
        private int _skip;
        private long _remaining;
        private bool _accept;
        /// <summary>Gets bounded payload buckets for this stream identifier.</summary>
        internal long[] Bytes { get; } = new long[BucketCount];
        /// <summary>Gets or sets whether this identifier has delivered a media PES or packaged representation.</summary>
        internal bool IsMedia { get; set; }

        /// <summary>Skips split PES headers and bounded-PES stuffing before counting elementary payload.</summary>
        internal void Observe(ReadOnlySpan<byte> payload, bool starts, int slot)
        {
            if (starts)
            {
                _headerCount = 0;
                _skip = 0;
                _remaining = 0;
                _accept = false;
            }
            if (_headerCount < _header.Length)
            {
                var copied = Math.Min(payload.Length, _header.Length - _headerCount);
                payload[..copied].CopyTo(_header.AsSpan(_headerCount));
                _headerCount += copied;
                payload = payload[copied..];
                if (_headerCount != _header.Length)
                {
                    return;
                }
                var streamId = _header[3];
                _accept = _header[0] == 0 && _header[1] == 0 && _header[2] == 1 &&
                    (streamId is >= 0xc0 and <= 0xef or 0xbd or 0xfd) && (_header[6] & 0xc0) == 0x80;
                if (!_accept)
                {
                    return;
                }
                IsMedia = true;
                _skip = _header[8];
                var length = (_header[4] << 8) | _header[5];
                _remaining = length == 0 ? long.MaxValue : Math.Max(0, length - 3 - _skip);
            }
            if (!_accept)
            {
                return;
            }
            var skipped = Math.Min(_skip, payload.Length);
            _skip -= skipped;
            payload = payload[skipped..];
            var count = Math.Min(_remaining, payload.Length);
            Bytes[slot] += count;
            _remaining -= count;
        }
    }
}

/// <summary>Applies current measurements without replacing reported metadata or configured encoding targets.</summary>
public static class StreamBitRateProjection
{
    /// <summary>Matches TS PIDs or packaged representation identifiers to the stage's known media tracks.</summary>
    public static ActiveStreamMediaSnapshot? Apply(ActiveStreamMediaSnapshot? media, StreamBitRateSnapshot? rates)
    {
        if (media is null || rates is null)
        {
            return media;
        }
        return media with
        {
            MeasuredRate = rates,
            Tracks = media.Tracks.Select(track => track with
            {
                MeasuredBitRate = track.BitRateStreamId is { } id && rates.Tracks.TryGetValue(id, out var rate) ? rate : null
            }).ToArray()
        };
    }
}
