using Aronia.Operations;

namespace Aronia.AspNetCore;

/// <summary>
/// Caps the long-lived SSE streams open on this replica: per token (a preview token or an API token), per person over all
/// their tokens, and in all.
/// </summary>
public sealed class StreamLimits(int perToken, int perPerson, int total)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, int> _perToken = [];
    private readonly Dictionary<(ActorKind Kind, string Id), int> _perPerson = [];
    private int _total;

    /// <summary>
    /// A lease on one stream, which counts for the token and for the person (or service) behind it, released when disposed;
    /// null when a cap is reached, and then nothing is counted.
    /// </summary>
    public IDisposable? TryAcquire(Guid token, ActorKind kind, string person)
    {
        var who = (kind, person);
        lock (_gate)
        {
            if (_total >= total || _perToken.GetValueOrDefault(token) >= perToken || _perPerson.GetValueOrDefault(who) >= perPerson)
            {
                return null;
            }
            _perToken[token] = _perToken.GetValueOrDefault(token) + 1;
            _perPerson[who] = _perPerson.GetValueOrDefault(who) + 1;
            _total++;
        }
        return new Lease(this, token, who);
    }

    /// <summary>How many streams are open (for tests).</summary>
    public int Open
    {
        get
        {
            lock (_gate)
            {
                return _total;
            }
        }
    }

    private void Release(Guid token, (ActorKind Kind, string Id) person)
    {
        lock (_gate)
        {
            _total--;
            Decrement(_perToken, token);
            Decrement(_perPerson, person);
        }
    }

    private static void Decrement<TKey>(Dictionary<TKey, int> counts, TKey key) where TKey : notnull
    {
        if (counts[key] <= 1)
        {
            counts.Remove(key);
        }
        else
        {
            counts[key]--;
        }
    }

    private sealed class Lease(StreamLimits owner, Guid token, (ActorKind Kind, string Id) person) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(token, person);
            }
        }
    }
}
