using Xunit;

namespace Lineup.Core.Tests.Streaming;

/// <summary>
/// Verifies provider-neutral physical capacity accounting.
/// </summary>
public sealed class PhysicalCapacityLeaseRegistryTests
{
    /// <summary>Verifies overlapping walls share existing cameras and rejected groups reserve no partial capacity.</summary>
    [Fact]
    public async Task TryAcquireGroupAsync_OverlappingGroups_AreAllOrNothing()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var id = PhysicalDeviceId.New();
        var keys = Enumerable.Range(0, 4).Select(index => new PhysicalAcquisitionKey(new(id, index.ToString()), "")).ToArray();
        var first = await registry.TryAcquireGroupAsync(id, keys[..2], new(3), TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        var second = await registry.TryAcquireGroupAsync(id, keys[1..3], new(3), TestContext.Current.CancellationToken);
        Assert.NotNull(second);

        try
        {
            // Act
            var rejected = await registry.TryAcquireGroupAsync(id, [keys[0], keys[3]], new(3), TestContext.Current.CancellationToken);
            var diagnostics = Assert.Single(registry.GetDiagnostics());
            foreach (var lease in first)
            {
                await lease.DisposeAsync();
            }
            var retained = Assert.Single(registry.GetDiagnostics());

            // Assert
            Assert.Null(rejected);
            Assert.Equal(3, diagnostics.ActiveAcquisitions);
            Assert.Equal(4, diagnostics.Receivers);
            Assert.Equal(2, retained.ActiveAcquisitions);
            Assert.Equal(2, retained.Receivers);
        }
        finally
        {
            foreach (var lease in first.Concat(second))
            {
                await lease.DisposeAsync();
            }
        }
        Assert.Empty(registry.GetDiagnostics());
    }

    /// <summary>Verifies concurrent distinct acquisitions cannot exceed finite capacity.</summary>
    [Fact]
    public async Task TryAcquireAsync_ConcurrentDifferentAcquisitions_GrantsOnlyCapacity()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var deviceId = PhysicalDeviceId.New();
        var keys = Enumerable.Range(0, 8).Select(index => new PhysicalAcquisitionKey(new SourceChannelId(deviceId, $"{index}.1"), "none")).ToArray();

        // Act
        var leases = await Task.WhenAll(keys.Select(key => registry.TryAcquireAsync(deviceId, key, new PhysicalTunerCapacity(2), TestContext.Current.CancellationToken).AsTask()));

        // Assert
        Assert.Equal(2, leases.Count(lease => lease is not null));
        foreach (var lease in leases)
        {
            if (lease is not null)
            {
                await lease.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Verifies identical acquisitions share one finite tuner slot across receivers.
    /// </summary>
    [Fact]
    public async Task TryAcquireAsync_SameAcquisition_SharesCapacity()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var deviceId = PhysicalDeviceId.New();
        var firstKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "7.1"), "none");
        var secondKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "9.1"), "none");

        // Act
        await using var first = await registry.TryAcquireAsync(deviceId, firstKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);
        await using var shared = await registry.TryAcquireAsync(deviceId, firstKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);
        await using var rejected = await registry.TryAcquireAsync(deviceId, secondKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(first);
        Assert.NotNull(shared);
        Assert.Null(rejected);
        var diagnostics = Assert.Single(registry.GetDiagnostics());
        Assert.Equal(1, diagnostics.ActiveAcquisitions);
        Assert.Equal(2, diagnostics.Receivers);
    }

    /// <summary>Verifies capacity checks reuse shared acquisitions, reject only new keys beyond capacity, and reserve nothing.</summary>
    [Fact]
    public async Task CanAcquire_FullDevice_AllowsSharedKeyWithoutReserving()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var deviceId = PhysicalDeviceId.New();
        var capacity = new PhysicalTunerCapacity(1);
        var activeKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "7.1"), "none");
        var newKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "9.1"), "none");
        var emptyDeviceAllowed = registry.CanAcquire(deviceId, [newKey], capacity);
        await using var active = await registry.TryAcquireAsync(deviceId, activeKey, capacity, TestContext.Current.CancellationToken);

        // Act
        var sharedAllowed = registry.CanAcquire(deviceId, [activeKey], capacity);
        var newAllowed = registry.CanAcquire(deviceId, [activeKey, newKey], capacity);
        var unboundedAllowed = registry.CanAcquire(deviceId, [newKey], new PhysicalTunerCapacity(null));

        // Assert
        Assert.True(emptyDeviceAllowed);
        Assert.True(sharedAllowed);
        Assert.False(newAllowed);
        Assert.True(unboundedAllowed);
        Assert.Equal(1, Assert.Single(registry.GetDiagnostics()).Receivers);
    }

    /// <summary>Verifies final shared release frees its physical tuner slot.</summary>
    [Fact]
    public async Task DisposeAsync_FinalSharedLease_FreesSlot()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var deviceId = PhysicalDeviceId.New();
        var sharedKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "7.1"), "none");
        var nextKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "9.1"), "none");
        var first = await registry.TryAcquireAsync(deviceId, sharedKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);
        var second = await registry.TryAcquireAsync(deviceId, sharedKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);

        // Act
        await first!.DisposeAsync();
        var occupied = await registry.TryAcquireAsync(deviceId, nextKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);
        await second!.DisposeAsync();
        var available = await registry.TryAcquireAsync(deviceId, nextKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(occupied);
        Assert.NotNull(available);
        await available.DisposeAsync();
    }

    /// <summary>Verifies output-profile-specific acquisitions consume distinct finite slots.</summary>
    [Fact]
    public async Task TryAcquireAsync_DifferentProfiles_IsolatesCapacity()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var deviceId = PhysicalDeviceId.New();
        var source = new SourceChannelId(deviceId, "7.1");

        // Act
        await using var first = await registry.TryAcquireAsync(deviceId, new PhysicalAcquisitionKey(source, "none"), new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);
        await using var rejected = await registry.TryAcquireAsync(deviceId, new PhysicalAcquisitionKey(source, "mobile"), new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(first);
        Assert.Null(rejected);
    }

    /// <summary>Verifies cancellation before acquisition cannot leak capacity.</summary>
    [Fact]
    public async Task TryAcquireAsync_Canceled_DoesNotLeakLease()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var deviceId = PhysicalDeviceId.New();
        var key = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "7.1"), "none");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act
        var exception = Record.Exception(() =>
            registry.TryAcquireAsync(deviceId, key, new PhysicalTunerCapacity(1), cancellation.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        await using var subsequent = await registry.TryAcquireAsync(deviceId, key, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);
        Assert.NotNull(subsequent);
    }

    /// <summary>Verifies disposal remains safe after a consumer failure.</summary>
    [Fact]
    public async Task DisposeAsync_AfterConsumerFailure_DoesNotLeakLease()
    {
        // Arrange
        var registry = new PhysicalCapacityLeaseRegistry();
        var deviceId = PhysicalDeviceId.New();
        var firstKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "7.1"), "none");
        var secondKey = new PhysicalAcquisitionKey(new SourceChannelId(deviceId, "9.1"), "none");
        var lease = await registry.TryAcquireAsync(deviceId, firstKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);

        // Act
        await lease!.DisposeAsync();
        await lease.DisposeAsync();
        await using var subsequent = await registry.TryAcquireAsync(deviceId, secondKey, new PhysicalTunerCapacity(1), TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(subsequent);
        Assert.Single(registry.GetDiagnostics());
    }
}
