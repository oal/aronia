using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Example.Model;

namespace Aronia.Cli.IntegrationTests;

/// <summary><c>aronia sync files</c> against a host that pulled from another: page by page, a dry run first, and again with nothing left; and a push uploading the files its target lacks.</summary>
public sealed class SyncCommandTests
{
    private const string Namespace = "7a1f4c2d-9b3e-4f8a-b6d5-0c1e2f3a4b5c";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Id(string key) => Aronia.Plans.DeterministicId.Create(Guid.Parse(Namespace), key).ToString();

    private static async Task<(CliSession Cli, AroniaTestHost Source, AroniaTestHost Target)> PushSessionAsync()
    {
        var source = await SampleHost.StartAsync(listen: true);
        var target = await SampleHost.StartAsync(listen: true);
        var cli = new CliSession(source);
        await File.WriteAllTextAsync(Path.Combine(cli.Home, "aronia.json"), new JsonObject
        {
            ["environments"] = new JsonObject
            {
                ["local"] = new JsonObject { ["url"] = source.Address!.ToString() },
                ["staging"] = new JsonObject { ["url"] = target.Address!.ToString() },
            },
        }.ToJsonString(), Ct);
        await cli.LoginAsync();
        (await cli.RunAsync("login", "--env", "staging")).Ok();
        return (cli, source, target);
    }

    private static async Task<string> RestrictedPlanAsync(CliSession cli)
    {
        var folder = Directory.CreateDirectory(Path.Combine(cli.Home, "plan")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "files"));
        await File.WriteAllBytesAsync(Path.Combine(folder, "files", "dot.png"), Convert.FromBase64String(Png), Ct);
        var path = Path.Combine(folder, "plan.yaml");
        await File.WriteAllTextAsync(path, $"version: 1\nnamespace: {Namespace}\nchangeset: {{ title: Members }}\npublish: true\nsteps:\n"
            + "  - create: image\n    key: members-only\n    visibility: [members]\n    fields: { blob: { $blob: \"@files/dot.png\" }, alt: Members only }\n", Ct);
        return path;
    }

    [Fact]
    public async Task Sync_push_reads_a_restricted_assets_file_from_the_Authoring_API_and_uploads_it()
    {
        var (cli, source, target) = await PushSessionAsync();
        using var session = cli;
        await using var sourceHost = source;
        await using var targetHost = target;
        var plan = await RestrictedPlanAsync(cli);
        (await cli.RunAsync("apply", plan)).Ok();
        await source.WaitForEventsAsync(Ct);

        var pushed = (await cli.RunAsync("sync", "push", "--to", "staging", "--env", "local")).Ok();
        Assert.Equal("published", (string?)pushed.Data!["step"]);
        Assert.DoesNotContain("access=", pushed.Out + pushed.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"access\"", pushed.Out + pushed.Error, StringComparison.OrdinalIgnoreCase);
        var entry = (await cli.RunAsync("get", Id("members-only"), "--env", "staging", "--full")).Ok().Data!;
        Assert.Equal("Members only", (string?)entry["fields"]!["alt"]);
        Assert.Equal("[\"members\"]", entry["sys"]!["visibility"]!.ToJsonString());
        var sha = (string)entry["fields"]!["blob"]!["sha256"]!;
        using var response = await target.Authoring.GetAsync($"uploads/{sha}/file", Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(Convert.FromBase64String(Png), await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "refused", "missingPermission", "The actor isn't allowed to read this file.")]
    [InlineData(HttpStatusCode.NotFound, "not_found", "asset", "The blob 6b7fa434f92a's file is missing from the blob store.")]
    public async Task Sync_push_says_why_a_file_cannot_be_read(HttpStatusCode status, string code, string reason, string detail)
    {
        var (cli, source, target) = await PushSessionAsync();
        using var session = cli;
        await using var sourceHost = source;
        await using var targetHost = target;
        var plan = await RestrictedPlanAsync(cli);
        (await cli.RunAsync("apply", plan)).Ok();
        await source.WaitForEventsAsync(Ct);
        cli.WrapHandler = inner => new RefusingUploads(inner, status, code, reason, detail);

        var refused = await cli.RunAsync("sync", "push", "--to", "staging", "--env", "local");

        Assert.NotEqual(0, refused.Exit);
        Assert.Contains(Id("members-only"), refused.Problem["message"]!.ToString(), StringComparison.Ordinal);
        Assert.Contains(detail, refused.Problem["message"]!.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("access=", refused.Out + refused.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"access\"", refused.Out + refused.Error, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RefusingUploads(HttpMessageHandler inner, HttpStatusCode status, string code, string reason, string detail) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.Contains("/uploads/", StringComparison.Ordinal) == true
                && request.RequestUri.AbsolutePath.EndsWith("/file", StringComparison.Ordinal))
            {
                var problem = new JsonObject { ["code"] = code, ["reason"] = reason, ["detail"] = detail };
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(problem.ToJsonString(), Encoding.UTF8, "application/json") });
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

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
