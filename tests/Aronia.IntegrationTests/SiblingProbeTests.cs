using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Storage;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// The sibling keys a publish reads (<see cref="IContentStore.GetPublishInputsAsync"/>): each storage must answer as the siblings held in
/// memory do (<see cref="SiblingKeyList"/>), over random places in two sites, at the top level and below pages, with any part of them published.
/// <c>ARONIA_PROPERTY_ITERATIONS</c> runs more of it.
/// </summary>
public sealed class SiblingProbeTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_publish_reads_the_keys_of_the_siblings_it_does_not_place()
    {
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(60, n) : 60;
        await using var host = await Routes.StartAsync();
        await using var connection = await TestDb.OpenAsync(host);
        var answers = new int[3];
        for (var seed = 1; seed <= rounds; seed++)
        {
            var random = new Random(seed);
            var pages = Enumerable.Range(0, random.Next(2, 40)).Select(_ => Guid.CreateVersion7()).ToList();
            Guid?[] parents = [null, pages[0], pages[1]];
            string[] sites = ["main", "docs"];
            // Few different keys, so that probes meet, and none twice under one parent.
            var places = pages.Select(p => (Entry: p, Site: Pick(sites), Parent: Pick(parents), Key: Key())).DistinctBy(p => (p.Site, p.Parent, p.Key)).ToList();
            var sql = new StringBuilder("DELETE FROM aronia.placements; DELETE FROM aronia.entries;\n");
            foreach (var page in pages)
            {
                sql.Append(CultureInfo.InvariantCulture, $"INSERT INTO aronia.entries (id, type, site_id, created_at, created_by) VALUES ('{page}', 'landingPage', 'main', '2027-03-01T10:00:00.000000Z', '{{}}');\n");
            }
            foreach (var (entry, site, parent, key) in places)
            {
                var below = parent is { } id ? $"'{id}'" : "NULL";
                sql.Append(CultureInfo.InvariantCulture, $"INSERT INTO aronia.placements (entry_id, parent_id, sort_key, site_id, tree_path) VALUES ('{entry}', {below}, '{key}', '{site}', '{entry}');\n");
            }
            await using (var command = connection.Command(sql.ToString()))
            {
                await command.ExecuteNonQueryAsync(Ct);
            }

            // From none of them to all, and one that isn't placed.
            var share = random.Next(0, 5);
            Guid[] placed = [.. places.Where(_ => random.Next(4) < share).Select(p => p.Entry), Guid.CreateVersion7()];
            var expected = new SiblingKeyList(places.Where(p => !placed.Contains(p.Entry)).Select(p => (p.Site, p.Parent, p.Key)));
            var probes = Enumerable.Range(0, random.Next(1, 40))
                .Select(_ => new SiblingProbe(Pick(sites), Pick(parents), random.Next(5) == 0 ? null : Key())).Distinct().ToList();
            await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
            var actual = (await session.Content.GetPublishInputsAsync(placed, null, [], probes, Ct)).Siblings;
            foreach (var (site, parent, key) in probes)
            {
                if (key is null)
                {
                    Assert.Equal(expected.Last(site, parent), actual.Last(site, parent));
                }
                else
                {
                    var (first, next) = expected.From(site, parent, key);
                    Assert.Equal((first, next), actual.From(site, parent, key));
                    answers[first is null ? 0 : next is null ? 1 : 2]++;
                }
            }

            T Pick<T>(T[] of) => of[random.Next(of.Length)];

            string Key() => $"V{random.Next(20):D2}" + (random.Next(3) == 0 ? "a" : "");
        }
        output.WriteLine($"Keys at or after a key: none {answers[0]}, one {answers[1]}, two {answers[2]}");
        Assert.All(answers, a => Assert.True(a > 0));
    }
}
