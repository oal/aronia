using System.Runtime.InteropServices;

namespace Aronia.Operations;

/// <summary>
/// Which refusals this process records in the event log, which keeps them for good (docs/spec/09-security.md#audit): the same one
/// (actor, operation, reason, entry and changeset) once a minute, and at most <see cref="PerActor"/> a minute for an actor, so a client that
/// tries again and again can't fill the log. What it leaves out is still counted by the <c>aronia.operation.executions</c> metric.
/// </summary>
internal sealed class RefusalLimit(TimeProvider clock)
{
    public const int PerActor = 30;

    /// <summary>The most kept in memory, and recorded, in a minute.</summary>
    public const int Total = 5_000;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private readonly HashSet<(string Actor, string Operation, string? Reason, Guid? Entry, Guid? Changeset)> _seen = [];
    private readonly Dictionary<string, int> _actors = new(StringComparer.Ordinal);
    private long _started = clock.GetTimestamp();

    public bool Takes(string actor, string operation, string? reason, Guid? entry, Guid? changeset)
    {
        lock (_lock)
        {
            if (clock.GetElapsedTime(_started) >= Window)
            {
                _seen.Clear();
                _actors.Clear();
                _started = clock.GetTimestamp();
            }
            if (_seen.Count >= Total || _actors.GetValueOrDefault(actor) >= PerActor || !_seen.Add((actor, operation, reason, entry, changeset)))
            {
                return false;
            }
            CollectionsMarshal.GetValueRefOrAddDefault(_actors, actor, out _)++;
            return true;
        }
    }
}
