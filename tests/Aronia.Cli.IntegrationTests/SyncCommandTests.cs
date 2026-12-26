using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.Cli.IntegrationTests;

/// <summary><c>aronia sync files</c> against a host that pulled from another: page by page, a dry run first, and again with nothing left.</summary>
public sealed class SyncCommandTests
{
    [Fact]
    public async Task Sync_files_fetches_every_file_page_by_page_and_refuses_an_unknown_source()
    {
        await using var source = await SampleHost.StartAsync(listen: true);
        using (var seeding = new CliSession(source))
        {
            // The source listens on a port of its own, and the CLI reaches it over the network: aronia.json names that address
            // (never samples/aronia.json's, which is a developer's own host), with the sample's seed plan.
            File.WriteAllText(Path.Combine(seeding.Home, "aronia.json"), new JsonObject
            {
                ["environments"] = new JsonObject { ["local"] = new JsonObject { ["url"] = source.Address!.ToString() } },
                ["seed"] = Repo.PathOf("samples", "seed", "plan.yaml"),
            }.ToJsonString());
            await seeding.LoginAsync();
            (await seeding.RunAsync("seed")).Ok();
        }
        // Every file the seed's assets have (its three pictures), once the source's feed shows them.
        var files = 0;
        await source.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((files = (await source.ExecuteAsync(new Sync.GetSyncChanges { Limit = 500 })).Items.Where(i => i.Live && i.Blobs is { Count: > 0 }).Select(i => i.Blobs![0].Sha256).Distinct().Count()) < 3)
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's feed shows the seed's files");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        var token = (await source.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
        await using var target = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:old:Url"] = source.Address!.ToString(),
            ["Aronia:Sync:Sources:old:Token"] = token,
            ["Aronia:Sync:PageSize"] = "5",
        });
        using var cli = new CliSession(target);
        await cli.LoginAsync();
        // Each step has a key of its own, so an idempotent pull still walks every page and publishes.
        var pulled = (await cli.RunAsync("sync", "pull", "--from", "old", "--idempotency-key", "pull-1")).Ok();
        Assert.Equal("published", (string?)pulled.Data!["step"]);
        Assert.True((int)pulled.Data!["written"]! > 5, pulled.Out);
        var replayed = (await cli.RunAsync("sync", "pull", "--from", "old", "--idempotency-key", "pull-1")).Ok();
        Assert.True(JsonNode.DeepEquals(pulled.Data, replayed.Data), $"{pulled.Data}\n{replayed.Data}");
        Assert.Equal("upToDate", (string?)(await cli.RunAsync("sync", "pull", "--from", "old")).Ok().Data!["step"]);

        var unknown = await cli.RunAsync("sync", "files", "--from", "olf");
        Assert.NotEqual(0, unknown.Exit);
        Assert.Equal("syncSource", (string?)unknown.Problem["reason"]);

        var dry = (await cli.RunAsync("sync", "files", "--from", "old", "--limit", "1", "--dry-run")).Ok().Data!;
        Assert.Equal(files, (int)dry["wouldFetch"]!);
        Assert.Equal(files, (long)dry["left"]!);

        // A page a file: every page is fetched, none fails and none is left.
        var run = (await cli.RunAsync("sync", "files", "--from", "old", "--limit", "1")).Ok();
        Assert.Equal(files, (int)run.Data!["fetched"]!);
        Assert.Empty(run.Data["failed"]!.AsArray());
        Assert.Equal(0, (long)run.Data["left"]!);

        var again = (await cli.RunAsync("sync", "files")).Ok().Data!;
        Assert.Equal(0, (int)again["fetched"]!);
        Assert.Equal(0, (int)again["present"]!);
        Assert.Equal(0, (long)again["left"]!);
    }
}
