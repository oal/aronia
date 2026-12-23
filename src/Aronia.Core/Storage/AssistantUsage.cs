namespace Aronia.Storage;

/// <summary>A model call's tokens by kind: uncached input, cache writes, cache reads and output.</summary>
public readonly record struct AssistantTokens(long Input, long CacheWrite, long CacheRead, long Output)
{
    public static AssistantTokens operator +(AssistantTokens a, AssistantTokens b) =>
        new(a.Input + b.Input, a.CacheWrite + b.CacheWrite, a.CacheRead + b.CacheRead, a.Output + b.Output);
}

/// <summary>
/// What the admin assistant keeps in the host's database (docs/spec/08-agents.md#limits-and-cost): the tokens each person
/// spent per day (UTC) and model, and the turn each person has running. A service of its own beside <see cref="IStorage"/>,
/// as only a host with the assistant has the tables, and each call is a transaction of its own.
/// </summary>
public interface IAssistantUsageStore
{
    /// <summary>Makes the tables if they aren't there.</summary>
    Task EnsureAsync(CancellationToken ct);

    /// <summary>
    /// Takes the person's running turn for <paramref name="turn"/>, or keeps it for <paramref name="lease"/> longer: false
    /// when another turn holds it. One statement on the row, in the database's time.
    /// </summary>
    Task<bool> HoldTurnAsync(string userId, Guid turn, TimeSpan lease, CancellationToken ct);

    /// <summary>Ends the person's running turn, if it is still <paramref name="turn"/>.</summary>
    Task ReleaseTurnAsync(string userId, Guid turn, CancellationToken ct);

    /// <summary>Adds a step's tokens (and a turn, when <paramref name="turn"/>) to the person's day.</summary>
    Task RecordAsync(string userId, DateOnly day, string model, AssistantTokens tokens, bool turn, CancellationToken ct);

    /// <summary>The person's tokens on a day, per model.</summary>
    Task<IReadOnlyDictionary<string, AssistantTokens>> ReadAsync(string userId, DateOnly day, CancellationToken ct);

    /// <summary>Removes all that is kept about a person, whose user was deleted.</summary>
    Task DeleteUserAsync(string userId, CancellationToken ct);

    /// <summary>Removes the days before <paramref name="before"/>; returns how many rows went.</summary>
    Task<int> PruneAsync(DateOnly before, CancellationToken ct);
}
