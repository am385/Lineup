namespace Lineup.Core.Streaming;

/// <summary>Indicates that a reader exceeded a shared-stream buffer budget without stopping the acquisition.</summary>
/// <param name="message">The buffer limit that was exceeded.</param>
public sealed class StreamSubscriptionEvictedException(string message) : IOException(message);
