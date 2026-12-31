using Aronia.Live;

namespace Aronia.AspNetCore;

/// <summary>
/// Caps the live streams open on this replica, per API token and in all (<c>Aronia:Live:StreamsPerToken</c>,
/// <c>Aronia:Live:Streams</c>).
/// </summary>
public sealed class LiveStreamLimits(LiveOptions options)
{
    private readonly StreamLimits _limits = new(options.StreamsPerToken, options.Streams);

    /// <summary>A lease on one stream, released when disposed; null when a cap is reached.</summary>
    public IDisposable? TryAcquire(Guid tokenId) => _limits.TryAcquire(tokenId);

    /// <summary>How many streams are open (for tests).</summary>
    public int Open => _limits.Open;
}
