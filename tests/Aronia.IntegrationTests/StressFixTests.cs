using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the load and soak harness (scripts/stress/stress.sh).
/// </summary>
public sealed class StressFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The first listings after a fresh start asked for the cursor key at once: the request whose insert lost the race
    /// read the table with a snapshot from before the winner committed, got no key, and answered 500
    /// (HMACSHA256.HashData with a null key). Every concurrent first caller gets the one key that was made.
    /// </summary>
    [Fact]
    public async Task Concurrent_first_calls_for_a_system_key_all_get_the_key_that_was_made()
    {
        await using var host = await Hosts.StartAsync();
        var store = host.Services.GetRequiredService<IStorage>().Query;
        for (var round = 0; round < 20; round++)
        {
            var name = $"test.race.{round}";
            using var start = new ManualResetEventSlim();
            var calls = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                start.Wait(Ct);
                return await store.GetSystemKeyAsync(name, Ct);
            }, Ct)).ToList();
            start.Set();
            var keys = await Task.WhenAll(calls);
            Assert.All(keys, key => Assert.NotNull(key));
            Assert.Single(keys.Select(Convert.ToBase64String).Distinct());
        }
    }
}
