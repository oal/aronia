namespace Aronia.AspNetCore;

/// <summary>
/// Caps the long-lived SSE streams open on this replica, per key (a preview token or an API token) and in all.
/// </summary>
public sealed class StreamLimits(int perKey, int total)
{
    private readonly Dictionary<Guid, int> _perKey = [];
    private int _total;

    /// <summary>A lease on one stream, released when disposed; null when a cap is reached.</summary>
    public IDisposable? TryAcquire(Guid key)
    {
        lock (_perKey)
        {
            var mine = _perKey.GetValueOrDefault(key);
            if (_total >= total || mine >= perKey)
            {
                return null;
            }
            _perKey[key] = mine + 1;
            _total++;
        }
        return new Lease(this, key);
    }

    /// <summary>How many streams are open (for tests).</summary>
    public int Open
    {
        get
        {
            lock (_perKey)
            {
                return _total;
            }
        }
    }

    private void Release(Guid key)
    {
        lock (_perKey)
        {
            _total--;
            if (_perKey[key] <= 1)
            {
                _perKey.Remove(key);
            }
            else
            {
                _perKey[key]--;
            }
        }
    }

    private sealed class Lease(StreamLimits owner, Guid key) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(key);
            }
        }
    }
}
