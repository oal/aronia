using Aronia.Storage;

namespace Aronia.AspNetCore;

/// <summary>
/// Caps the preview streams open on this replica, per preview token, per person who made the tokens, and in all
/// (<c>Aronia:Query:PreviewStreamsPerToken</c>, <c>Aronia:Query:PreviewStreamsPerPerson</c>, <c>Aronia:Query:PreviewStreams</c>), and holds the stream's timings: it wakes on the event log's NOTIFY, re-checks its
/// token every <see cref="RecheckToken"/>, and queries without a wake-up only every <see cref="Fallback"/>.
/// </summary>
public sealed class PreviewStreamLimits(Aronia.Query.QueryOptions options)
{
    /// <summary>How often the loop looks at the clock (expiry, keep-alives, the re-check and the fallback).</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    /// <summary>How often the token is authenticated again, so a revoked token's stream ends.</summary>
    public static readonly TimeSpan RecheckToken = TimeSpan.FromSeconds(30);

    /// <summary>How often the event log is queried when no NOTIFY woke the stream.</summary>
    public static readonly TimeSpan Fallback = TimeSpan.FromSeconds(10);

    private readonly StreamLimits _limits = new(options.PreviewStreamsPerToken, options.PreviewStreamsPerPerson, options.PreviewStreams);

    /// <summary>A lease on one stream, released when disposed; null when a cap is reached.</summary>
    public IDisposable? TryAcquire(TokenRow token) => _limits.TryAcquire(token.Id, token.CreatedBy.Kind, token.CreatedBy.Id);

    /// <summary>How many streams are open (for tests).</summary>
    public int Open => _limits.Open;
}
