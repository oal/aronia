using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>The admin assistant's two tables in the site's file: made once, one turn at a time per person, no token lost.</summary>
public sealed class AssistantTests
{
    private const string Kari = "kari@example.com";

    private static readonly DateOnly Day = new(2027, 3, 1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<IAssistantUsageStore> StoreAsync(SqliteHost host)
    {
        var store = host.Services.GetRequiredService<IAssistantUsageStore>();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => store.EnsureAsync(Ct), Ct)));
        return store;
    }

    [Fact]
    public async Task A_person_has_one_turn_until_it_ends_or_its_lease_runs_out()
    {
        await using var host = await SqliteHost.StartAsync();
        var store = await StoreAsync(host);
        var turns = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();

        var held = await Task.WhenAll(turns.Select(turn => Task.Run(() => store.HoldTurnAsync(Kari, turn, TimeSpan.FromMinutes(1), Ct), Ct)));
        var winner = turns[Array.IndexOf(held, Assert.Single(held, h => h))];

        // Another person isn't held up; only the turn itself renews or ends itself.
        Assert.True(await store.HoldTurnAsync("ola@example.com", turns[0], TimeSpan.FromMinutes(1), Ct));
        Assert.True(await store.HoldTurnAsync(Kari, winner, TimeSpan.FromMinutes(1), Ct));
        await store.ReleaseTurnAsync(Kari, Guid.NewGuid(), Ct);
        Assert.False(await store.HoldTurnAsync(Kari, Guid.NewGuid(), TimeSpan.FromMinutes(1), Ct));
        Assert.True(await store.HoldTurnAsync(Kari, winner, TimeSpan.Zero, Ct));
        Assert.True(await store.HoldTurnAsync(Kari, turns.First(t => t != winner), TimeSpan.FromMinutes(1), Ct));
        Assert.False(await store.HoldTurnAsync(Kari, winner, TimeSpan.FromMinutes(1), Ct));
    }

    [Fact]
    public async Task Tokens_recorded_at_once_all_count_and_old_days_go()
    {
        await using var host = await SqliteHost.StartAsync();
        var store = await StoreAsync(host);

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => store.RecordAsync(Kari, Day, i % 2 == 0 ? "small" : "large", new AssistantTokens(1, 2, 3, 4), turn: true, Ct), Ct)));
        await store.RecordAsync(Kari, Day.AddDays(-1), "small", new AssistantTokens(9, 9, 9, 9), turn: true, Ct);

        var used = await store.ReadAsync(Kari, Day, Ct);
        Assert.Equal(new AssistantTokens(20, 40, 60, 80), used["small"]);
        Assert.Equal(new AssistantTokens(20, 40, 60, 80), used["large"]);
        Assert.Equal(1, await store.PruneAsync(Day, Ct));
        Assert.Empty(await store.ReadAsync(Kari, Day.AddDays(-1), Ct));
    }
}
