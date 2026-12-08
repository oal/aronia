namespace Aronia.AspNetCore;

/// <summary>
/// Caps the preview streams open on this replica, per preview token and in all (<c>Aronia:Query:PreviewStreamsPerToken</c>,
/// <c>Aronia:Query:PreviewStreams</c>), and holds the stream's timings: it wakes on the event log's NOTIFY, re-checks its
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

    private readonly Dictionary<Guid, int> _perToken = [];
    private int _total;

    /// <summary>A lease on one stream, released when disposed; null when a cap is reached.</summary>
    public IDisposable? TryAcquire(Guid tokenId)
    {
        lock (_perToken)
        {
            var mine = _perToken.GetValueOrDefault(tokenId);
            if (_total >= options.PreviewStreams || mine >= options.PreviewStreamsPerToken)
            {
                return null;
            }
            _perToken[tokenId] = mine + 1;
            _total++;
        }
        return new Lease(this, tokenId);
    }

    /// <summary>How many streams are open (for tests).</summary>
    public int Open
    {
        get
        {
            lock (_perToken)
            {
                return _total;
            }
        }
    }

    private void Release(Guid tokenId)
    {
        lock (_perToken)
        {
            _total--;
            if (_perToken[tokenId] <= 1)
            {
                _perToken.Remove(tokenId);
            }
            else
            {
                _perToken[tokenId]--;
            }
        }
    }

    private sealed class Lease(PreviewStreamLimits owner, Guid tokenId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(tokenId);
            }
        }
    }
}
