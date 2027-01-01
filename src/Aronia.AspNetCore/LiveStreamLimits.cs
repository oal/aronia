using Aronia.Live;
using Aronia.Operations;

namespace Aronia.AspNetCore;

/// <summary>
/// Caps the live streams open on this replica, per API token, per person over all their tokens, and in all
/// (<c>Aronia:Live:StreamsPerToken</c>, <c>Aronia:Live:StreamsPerPerson</c>, <c>Aronia:Live:Streams</c>).
/// </summary>
public sealed class LiveStreamLimits(LiveOptions options)
{
    private readonly StreamLimits _limits = new(options.StreamsPerToken, options.StreamsPerPerson, options.Streams);

    /// <summary>A lease on one stream, released when disposed; null when a cap is reached.</summary>
    public IDisposable? TryAcquire(Actor actor) => _limits.TryAcquire(actor.TokenId ?? Guid.Empty, actor.Kind, actor.Id);

    /// <summary>How many streams are open (for tests).</summary>
    public int Open => _limits.Open;
}
