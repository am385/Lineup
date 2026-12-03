using Lineup.Core.Common.Streaming;

namespace Lineup.Core.Extensibility.Streaming;

/// <summary>Describes one source dependency of a composed physical channel.</summary>
/// <param name="Request">Canonical physical source request.</param>
/// <param name="Available">Whether discovery currently reports an available source.</param>
public sealed record PhysicalCompositionInput(PhysicalStreamRequest Request, bool Available);

/// <summary>Places one optional video source in a normalized output rectangle.</summary>
/// <param name="SourceKey">Source provider key, or null for an empty slot.</param>
/// <param name="X">Normalized left boundary.</param>
/// <param name="Y">Normalized top boundary.</param>
/// <param name="Width">Normalized width.</param>
/// <param name="Height">Normalized height.</param>
public sealed record PhysicalCompositionTile(string? SourceKey, double X, double Y, double Width, double Height);

/// <summary>Immutable, generation-scoped multi-source composition description.</summary>
public sealed record PhysicalStreamComposition
{
    /// <summary>Gets the composed channel identity used for structured failures.</summary>
    public required SourceChannelId ChannelId { get; init; }

    /// <summary>Gets the display name for health reporting; it does not participate in media identity.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets the canonical media revision, excluding display names and temporary URLs.</summary>
    public required string Revision { get; init; }

    /// <summary>Gets the distinct physical source dependencies.</summary>
    public required IReadOnlyList<PhysicalCompositionInput> Inputs { get; init; }

    /// <summary>Gets optional video-grid geometry interpreted by the compositor, not by Core's source ownership or retention policies.</summary>
    public IReadOnlyList<PhysicalCompositionTile> Tiles { get; init; } = [];
}

/// <summary>Provides multi-source channel plans without taking ownership away from Core's shared acquisition graph.</summary>
public interface IPhysicalStreamCompositionCapability
{
    /// <summary>Refreshes a composition under current authorization, or returns null for an ordinary source channel.</summary>
    Task<PhysicalStreamComposition?> ResolveCompositionAsync(PhysicalStreamRequest request, CancellationToken cancellationToken);

    /// <summary>Opens an owned compositor whose dependencies are acquired and shared by Core.</summary>
    ValueTask<IPhysicalStreamLease> OpenCompositionAsync(
        PhysicalStreamComposition composition,
        Func<PhysicalStreamRequest, CancellationToken, ValueTask<IPhysicalStreamLease>> acquireInput,
        HardwareEncodingSettings encoding,
        CancellationToken cancellationToken);
}
