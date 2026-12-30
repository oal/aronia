using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>Reading several referenced entries costs the same number of statements however many there are.</summary>
public sealed class ReferencedBatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reading_many_referenced_entries_runs_a_fixed_number_of_statements()
    {
        await using var host = await SqliteHost.StartAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 20; i++)
        {
            ids.Add(await host.PageAsync($"page-{i}"));
        }
        var sqlite = (SqliteStorage)host.Storage;

        async Task<long> StatementsAsync(IReadOnlyCollection<Guid> read, ReadLocaleUrls? urls = null)
        {
            var before = sqlite.StatementCount;
            var rows = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["en"], read, whole: null, urls: urls, Ct);
            var ran = sqlite.StatementCount - before;
            Assert.Equal(read.Count, rows.Count);
            return ran;
        }

        var one = await StatementsAsync([ids[0]]);
        var many = await StatementsAsync(ids);
        Assert.Equal(one, many);
        Assert.True(many <= 8, $"Reading referenced entries ran {many} statements for {ids.Count} entries");

        // With the read locale's URL asked for, still a fixed cost.
        var oneUrls = await StatementsAsync([ids[0]], new ReadLocaleUrls("nb", ["nb", "en"], null));
        var manyUrls = await StatementsAsync(ids, new ReadLocaleUrls("nb", ["nb", "en"], null));
        Assert.Equal(oneUrls, manyUrls);

        // A mix of whole and stub rows in one read.
        var mixed = await host.Storage.Query.GetReferencedAsync(ReadSource.Published, "main", ["en"], ids.Take(2).ToList(), [ids[0]], null, Ct);
        Assert.True(mixed[0].Whole);
        Assert.Equal(ids[0], mixed[0].Id);
        Assert.False(mixed[1].Whole);
        Assert.Equal(ids[1], mixed[1].Id);
        Assert.NotNull(mixed[1].DocumentJson);
    }
}
