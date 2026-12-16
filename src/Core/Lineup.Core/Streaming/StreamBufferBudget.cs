using System.Buffers;
using System.Diagnostics.Metrics;

namespace Lineup.Core.Streaming;

/// <summary>Accounts distinct shared payload arrays and evicts lagging subscriptions without blocking producers.</summary>
internal sealed class StreamBufferBudget : IDisposable
{
    // Bound idle payload storage across graphs; the runtime shared pool can retain large streaming bursts per thread/core.
    private static readonly ArrayPool<byte> _sharedPayloadPool = ArrayPool<byte>.Create(64 * 1024, 4);
    private static readonly Meter _metrics = new("Lineup.Streaming");
    private static readonly UpDownCounter<long> _bufferedPayload = _metrics.CreateUpDownCounter<long>("lineup.streaming.buffered_bytes", "By", "Distinct payload bytes retained by shared-stream queues.");
    private static readonly Counter<long> _bufferEvictions = _metrics.CreateCounter<long>("lineup.streaming.buffer_evictions", description: "Subscriptions evicted by bounded buffering policy.");
    private readonly Lock _gate = new();
    private readonly HashSet<Subscription> _subscriptions = [];
    private readonly TimeProvider _clock;
    private readonly long _subscriberLimit;
    private readonly long _graphLimit;
    private readonly TimeSpan _maximumAge;
    private ITimer? _expiration;
    private bool _disposed;
    private long _retainedBytes;
    private long _retainedCapacity;
    private long _evictions;

    /// <summary>Initializes a graph-wide budget using a monotonic clock.</summary>
    internal StreamBufferBudget(StreamingResourceOptions options, TimeProvider clock, ArrayPool<byte>? payloadPool = null)
    {
        options.Validate();
        _clock = clock;
        PayloadPool = payloadPool ?? _sharedPayloadPool;
        _subscriberLimit = (long)options.SubscriberBufferMib * 1024 * 1024;
        _graphLimit = (long)options.GraphBufferMib * 1024 * 1024;
        _maximumAge = TimeSpan.FromSeconds(options.MaximumBufferAgeSeconds);
    }

    /// <summary>Gets distinct payload bytes retained by queues, counting shared arrays only once.</summary>
    internal long RetainedBytes { get { lock (_gate) { return _retainedBytes; } } }

    /// <summary>Gets the process-lifetime count of subscriptions evicted by this graph.</summary>
    internal long Evictions { get { lock (_gate) { return _evictions; } } }

    /// <summary>Gets the pool used for producer buffers and shared payload storage.</summary>
    internal ArrayPool<byte> PayloadPool { get; }

    /// <summary>Creates an empty subscription with an asynchronous eviction notification.</summary>
    internal Subscription Subscribe(Action<Eviction> evicted, TimeSpan startupGrace = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var subscription = new Subscription(this, evicted, startupGrace);
            _subscriptions.Add(subscription);
            return subscription;
        }
    }

    /// <summary>Publishes an exact-sized, non-pooled array whose bytes must remain immutable until every reader releases it.</summary>
    internal void Publish(byte[] payload, IEnumerable<Subscription> subscribers) => Publish(payload, payload.Length, subscribers, null);

    /// <summary>Copies borrowed bytes into sized pooled storage and publishes them without retaining the borrowed input.</summary>
    internal void PublishCopy(ReadOnlySpan<byte> payload, IEnumerable<Subscription> subscribers)
    {
        var buffer = PayloadPool.Rent(payload.Length);
        payload.CopyTo(buffer);
        PublishRented(buffer, payload.Length, subscribers);
    }

    /// <summary>Consumes a rental from <see cref="PayloadPool"/>, including on rejection or failure, and publishes only its valid bytes.</summary>
    internal void PublishRented(byte[] payload, int length, IEnumerable<Subscription> subscribers) => Publish(payload, length, subscribers, PayloadPool);

    private void Publish(byte[] payload, int length, IEnumerable<Subscription> subscribers, ArrayPool<byte>? pool)
    {
        lock (_gate)
        {
            Chunk? chunk = null;
            try
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(length, payload.Length);
                if (_disposed)
                {
                    return;
                }
                Expire();
                // Eviction can remove subscriptions; keep one stable snapshot for the whole publication.
                var receivers = subscribers.ToArray();
                foreach (var subscription in receivers)
                {
                    if (subscription.Completed || subscription.Bytes + length <= _subscriberLimit && subscription.Queue.Count < 2048)
                    {
                        continue;
                    }
                    if (subscription.Bytes + length <= _subscriberLimit && TryCompactStartupQueue(subscription, payload.Length))
                    {
                        continue;
                    }
                    var entryLimit = subscription.Queue.Count >= 2048;
                    Evict(subscription, entryLimit ? "The consumer exceeded its shared-stream queue-entry limit." : "The consumer exceeded its shared-stream byte budget.", entryLimit ? "entries" : "bytes");
                }
                const string aggregateReason = "The consumer was evicted to preserve the shared-stream memory budget.";
                while (_retainedCapacity + payload.Length > _graphLimit && Array.Exists(receivers, static subscription => !subscription.Completed))
                {
                    Subscription? slowest = null;
                    if (payload.Length <= _graphLimit)
                    {
                        foreach (var subscription in _subscriptions)
                        {
                            if (subscription.Bytes > 0 && (slowest is null || subscription.Bytes > slowest.Bytes))
                            {
                                slowest = subscription;
                            }
                        }
                    }
                    if (slowest is null)
                    {
                        foreach (var subscription in receivers)
                        {
                            if (!subscription.Completed)
                            {
                                Evict(subscription, aggregateReason, "aggregate");
                            }
                        }
                        break;
                    }
                    Evict(slowest, aggregateReason, "aggregate");
                }
                var receiverCount = 0;
                foreach (var subscription in receivers)
                {
                    if (!subscription.Completed)
                    {
                        receiverCount++;
                    }
                }
                if (receiverCount > 0)
                {
                    // A publication reference keeps storage alive during enqueueing and synchronous metric callbacks.
                    chunk = new Chunk(payload, length, _clock.GetTimestamp(), 1, pool);
                    _retainedBytes += length;
                    _retainedCapacity += payload.Length;
                    _bufferedPayload.Add(length);
                    foreach (var subscription in receivers)
                    {
                        if (subscription.Completed)
                        {
                            continue;
                        }
                        subscription.StartedAt ??= chunk.Timestamp;
                        subscription.Queue.Enqueue(new Cursor(chunk));
                        chunk.References++;
                        subscription.Bytes += length;
                        subscription.Available.TrySetResult();
                    }
                }
                ScheduleExpiration();
            }
            finally
            {
                if (chunk is not null)
                {
                    Release(chunk);
                }
                else
                {
                    pool?.Return(payload);
                }
            }
        }
    }

    /// <summary>Completes a subscription, preserving ordinary EOF data but releasing failed or explicitly closed queues immediately.</summary>
    internal void Complete(Subscription subscription, Exception? failure = null, bool discard = false)
    {
        lock (_gate)
        {
            subscription.Completed = true;
            subscription.Failure ??= failure;
            if (discard || failure is not null)
            {
                Drain(subscription);
            }
            if (subscription.Queue.Count == 0)
            {
                _subscriptions.Remove(subscription);
            }
            subscription.Available.TrySetResult();
            ScheduleExpiration();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _expiration?.Dispose();
            foreach (var subscription in _subscriptions.ToArray())
            {
                Complete(subscription, discard: true);
            }
        }
    }

    private async ValueTask<int> ReadAsync(Subscription subscription, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0)
        {
            return 0;
        }
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task available;
            lock (_gate)
            {
                Expire();
                if (subscription.Failure is { } failure)
                {
                    throw new IOException("The shared stream subscription stopped.", failure);
                }
                if (subscription.Queue.TryPeek(out var cursor))
                {
                    var count = Math.Min(destination.Length, cursor.Chunk.Length - cursor.Offset);
                    cursor.Chunk.Payload.AsMemory(cursor.Offset, count).CopyTo(destination);
                    cursor.Offset += count;
                    if (cursor.Offset == cursor.Chunk.Length)
                    {
                        subscription.Queue.Dequeue();
                        Release(subscription, cursor.Chunk);
                        if (subscription.Completed && subscription.Queue.Count == 0)
                        {
                            _subscriptions.Remove(subscription);
                        }
                    }
                    ScheduleExpiration();
                    return count;
                }
                if (subscription.Completed)
                {
                    return 0;
                }
                if (subscription.Available.Task.IsCompleted)
                {
                    subscription.Available = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                available = subscription.Available.Task;
            }
            await available.WaitAsync(cancellationToken);
        }
    }

    private void Evict(Subscription subscription, string reason, string code)
    {
        var age = subscription.Queue.TryPeek(out var cursor) ? _clock.GetElapsedTime(cursor.Chunk.Timestamp) : TimeSpan.Zero;
        var startupAge = subscription.StartedAt is { } startedAt ? _clock.GetElapsedTime(startedAt) : TimeSpan.Zero;
        var snapshot = new Eviction(code, subscription.Bytes, subscription.Queue.Count, age, _retainedBytes, _retainedCapacity, _subscriberLimit, _graphLimit, _maximumAge, subscription.StartupGrace, startupAge);
        _evictions++;
        _bufferEvictions.Add(1, new KeyValuePair<string, object?>("reason", code));
        Complete(subscription, new StreamSubscriptionEvictedException(reason), discard: true);
        ThreadPool.QueueUserWorkItem(_ => subscription.Evicted(snapshot));
    }

    private void Drain(Subscription subscription)
    {
        while (subscription.Queue.TryDequeue(out var cursor))
        {
            Release(subscription, cursor.Chunk);
        }
    }

    private bool TryCompactStartupQueue(Subscription subscription, int incomingCapacity)
    {
        if (subscription.Queue.Count < 2048 || subscription.StartedAt is not { } startedAt || _clock.GetElapsedTime(startedAt) >= subscription.StartupGrace)
        {
            return false;
        }
        var availableCapacity = _graphLimit - _retainedCapacity - incomingCapacity;
        if (availableCapacity <= 0)
        {
            return false;
        }
        var cursors = subscription.Queue.ToArray();
        var maximumLength = (int)Math.Min(64 * 1024, availableCapacity);
        var end = cursors.Length;
        var start = end;
        var length = 0;
        while (end > 2)
        {
            start = end;
            length = 0;
            while (start > 1 && cursors[start - 1].Chunk.Length <= maximumLength - length)
            {
                length += cursors[--start].Chunk.Length;
            }
            if (end - start >= 2)
            {
                break;
            }
            end--;
        }
        if (end - start < 2)
        {
            return false;
        }
        var payload = new byte[length];
        var offset = 0;
        for (var index = start; index < end; index++)
        {
            cursors[index].Chunk.Payload.AsSpan(0, cursors[index].Chunk.Length).CopyTo(payload.AsSpan(offset));
            offset += cursors[index].Chunk.Length;
        }
        var chunk = new Chunk(payload, length, cursors[start].Chunk.Timestamp, 1);
        _retainedBytes += length;
        _retainedCapacity += payload.Length;
        subscription.Queue.Clear();
        for (var index = 0; index < start; index++)
        {
            subscription.Queue.Enqueue(cursors[index]);
        }
        subscription.Queue.Enqueue(new Cursor(chunk));
        for (var index = end; index < cursors.Length; index++)
        {
            subscription.Queue.Enqueue(cursors[index]);
        }
        // The replacement owns the same subscriber bytes. Report only the net graph change after ownership is settled.
        var retainedDelta = length;
        for (var index = start; index < end; index++)
        {
            retainedDelta -= ReleaseStorage(cursors[index].Chunk);
        }
        if (retainedDelta != 0)
        {
            _bufferedPayload.Add(retainedDelta);
        }
        return true;
    }

    private void Release(Subscription subscription, Chunk chunk)
    {
        subscription.Bytes -= chunk.Length;
        Release(chunk);
    }

    private void Release(Chunk chunk)
    {
        var released = ReleaseStorage(chunk);
        if (released != 0)
        {
            _bufferedPayload.Add(-released);
        }
    }

    private int ReleaseStorage(Chunk chunk)
    {
        if (--chunk.References == 0)
        {
            _retainedBytes -= chunk.Length;
            _retainedCapacity -= chunk.Payload.Length;
            chunk.Pool?.Return(chunk.Payload);
            return chunk.Length;
        }
        return 0;
    }

    private void Expire()
    {
        List<Subscription>? expired = null;
        foreach (var subscription in _subscriptions)
        {
            if (subscription.Queue.Count > 0 && RemainingAgeBudget(subscription) <= TimeSpan.Zero)
            {
                (expired ??= []).Add(subscription);
            }
        }
        if (expired is not null)
        {
            foreach (var subscription in expired)
            {
                Evict(subscription, "The consumer exceeded its shared-stream media age budget.", "age");
            }
        }
    }

    private bool CanStartFromBuffer(Subscription subscription, TimeSpan maximumAge, int minimumBytes)
    {
        lock (_gate)
        {
            return HasStartupWindow(subscription, maximumAge, minimumBytes);
        }
    }

    private bool HasStartupWindow(Subscription subscription, TimeSpan maximumAge, int minimumBytes) =>
        !subscription.Completed && subscription.Bytes >= minimumBytes && subscription.Bytes <= _subscriberLimit / 2 &&
        (!subscription.Queue.TryPeek(out var cursor) || _clock.GetElapsedTime(cursor.Chunk.Timestamp) < maximumAge);

    private int CopyStartupPrefix(Subscription subscription, Span<byte> destination, TimeSpan maximumAge)
    {
        lock (_gate)
        {
            if (!HasStartupWindow(subscription, maximumAge, minimumBytes: 1))
            {
                return 0;
            }
            var written = 0;
            foreach (var cursor in subscription.Queue)
            {
                var count = Math.Min(destination.Length - written, cursor.Chunk.Length - cursor.Offset);
                cursor.Chunk.Payload.AsSpan(cursor.Offset, count).CopyTo(destination[written..]);
                written += count;
                if (written == destination.Length)
                {
                    break;
                }
            }
            return written;
        }
    }

    private bool TryAlignStartupPrefix(Subscription subscription, int skip, TimeSpan maximumAge)
    {
        lock (_gate)
        {
            if (!HasStartupWindow(subscription, maximumAge, skip + 1))
            {
                return false;
            }
            while (skip > 0 && subscription.Queue.TryPeek(out var cursor))
            {
                var count = Math.Min(skip, cursor.Chunk.Length - cursor.Offset);
                cursor.Offset += count;
                skip -= count;
                if (cursor.Offset == cursor.Chunk.Length)
                {
                    subscription.Queue.Dequeue();
                    Release(subscription, cursor.Chunk);
                }
            }
            ScheduleExpiration();
            return true;
        }
    }

    private void ScheduleExpiration()
    {
        if (_disposed)
        {
            return;
        }
        TimeSpan? remaining = null;
        foreach (var subscription in _subscriptions)
        {
            if (subscription.Queue.Count > 0)
            {
                var ageBudget = RemainingAgeBudget(subscription);
                if (remaining is null || ageBudget < remaining.Value)
                {
                    remaining = ageBudget;
                }
            }
        }
        if (remaining is null)
        {
            _expiration?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }
        _expiration ??= _clock.CreateTimer(_ =>
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    Expire();
                    ScheduleExpiration();
                }
            }
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _expiration.Change(remaining.Value > TimeSpan.Zero ? remaining.Value : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private TimeSpan RemainingAgeBudget(Subscription subscription)
    {
        var remainingAge = _maximumAge - _clock.GetElapsedTime(subscription.Queue.Peek().Chunk.Timestamp);
        var remainingGrace = subscription.StartedAt is { } startedAt ? subscription.StartupGrace - _clock.GetElapsedTime(startedAt) : TimeSpan.Zero;
        return remainingGrace > remainingAge ? remainingGrace : remainingAge;
    }

    /// <summary>Captures the exceeded budget before eviction releases the subscriber's queued media.</summary>
    /// <param name="Reason">The age, bytes, entries, or aggregate budget that fired.</param>
    /// <param name="QueuedBytes">Bytes retained by the subscriber.</param>
    /// <param name="QueuedEntries">Payload entries retained by the subscriber.</param>
    /// <param name="OldestAge">Age of the oldest unread payload.</param>
    /// <param name="GraphBytes">Distinct valid payload bytes retained across the graph.</param>
    /// <param name="GraphCapacity">Distinct queued array capacity retained across the graph.</param>
    /// <param name="SubscriberLimit">The subscriber byte limit.</param>
    /// <param name="GraphLimit">The aggregate byte limit.</param>
    /// <param name="MaximumAge">The unread-media age limit.</param>
    /// <param name="StartupGrace">The one-time age grace measured from the first queued payload.</param>
    /// <param name="StartupAge">Elapsed time since the first queued payload.</param>
    internal sealed record Eviction(string Reason, long QueuedBytes, int QueuedEntries, TimeSpan OldestAge, long GraphBytes, long GraphCapacity, long SubscriberLimit, long GraphLimit,
        TimeSpan MaximumAge, TimeSpan StartupGrace, TimeSpan StartupAge);

    /// <summary>Tracks the shared ownership of one queued payload allocation.</summary>
    internal sealed class Chunk(byte[] payload, int length, long timestamp, int references, ArrayPool<byte>? pool = null)
    {
        /// <summary>Gets the owned bytes.</summary>
        internal byte[] Payload { get; } = payload;
        /// <summary>Gets the valid byte count, independent of rental capacity.</summary>
        internal int Length { get; } = length;
        /// <summary>Gets the pool to return storage to after the final reference, or null for exact-sized owned storage.</summary>
        internal ArrayPool<byte>? Pool { get; } = pool;
        /// <summary>Gets the enqueue timestamp.</summary>
        internal long Timestamp { get; } = timestamp;
        /// <summary>Gets or sets the number of queues retaining the array.</summary>
        internal int References { get; set; } = references;
    }

    /// <summary>Retains one subscriber's position without prematurely releasing its payload.</summary>
    internal sealed class Cursor(Chunk chunk)
    {
        /// <summary>Gets the retained allocation.</summary>
        internal Chunk Chunk { get; } = chunk;
        /// <summary>Gets or sets bytes consumed from the allocation.</summary>
        internal int Offset { get; set; }
    }

    /// <summary>Owns a byte-accounted queue, including its partially consumed head array.</summary>
    internal sealed class Subscription(StreamBufferBudget owner, Action<Eviction> evicted, TimeSpan startupGrace)
    {
        /// <summary>Gets payload retained by this reader; access requires the owning budget lock.</summary>
        internal Queue<Cursor> Queue { get; } = [];
        /// <summary>Gets or sets retained array bytes.</summary>
        internal long Bytes { get; set; }
        /// <summary>Gets the one-time startup age grace; byte and entry limits remain active.</summary>
        internal TimeSpan StartupGrace { get; } = startupGrace;
        /// <summary>Gets or sets the timestamp of the first queued payload; draining the queue does not renew it.</summary>
        internal long? StartedAt { get; set; }
        /// <summary>Gets or sets whether further publication is rejected.</summary>
        internal bool Completed { get; set; }
        /// <summary>Gets or sets the terminal failure.</summary>
        internal Exception? Failure { get; set; }
        /// <summary>Gets the deferred node-cleanup callback.</summary>
        internal Action<Eviction> Evicted { get; } = evicted;
        /// <summary>Gets or sets the pending-read signal.</summary>
        internal TaskCompletionSource Available { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Reads queued bytes within the graph budget.</summary>
        internal ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken) => owner.ReadAsync(this, destination, cancellationToken);

        /// <summary>Checks that queued input is recent and leaves byte headroom for the processor to catch up.</summary>
        internal bool CanStartFromBuffer(TimeSpan maximumAge, int minimumBytes = 0) => owner.CanStartFromBuffer(this, maximumAge, minimumBytes);

        /// <summary>Copies only already-buffered input, without consuming it or waiting for the producer.</summary>
        internal int CopyStartupPrefix(Span<byte> destination, TimeSpan maximumAge) => owner.CopyStartupPrefix(this, destination, maximumAge);

        /// <summary>Discards bytes preceding a verified start on a still-fresh, exclusively reserved reader.</summary>
        internal bool TryAlignStartupPrefix(int skip, TimeSpan maximumAge) => owner.TryAlignStartupPrefix(this, skip, maximumAge);

        /// <summary>Releases queued payload when its stream owner is disposed.</summary>
        internal void Close() => owner.Complete(this, discard: true);
    }
}
