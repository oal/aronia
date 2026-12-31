using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Cli.Host;
using Aronia.Operations.Entries;
using Aronia.Sync;
using Aronia.TestStorage;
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

    [Fact]
    public async Task Sync_pull_reports_an_unseen_pending_changeset_as_a_failure()
    {
        await using var source = await SampleHost.StartAsync(listen: true);
        var docs = (await source.ExecuteAsync(new CreateEntry
        {
            Type = "docPage", Site = "docs", Fields = new JsonObject { ["heading"] = "Help", ["slug"] = "help" },
        })).Entry.Id;
        await source.ExecuteAsync(new PublishEntry { Entry = docs });
        var main = (await source.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage", Site = "main", Fields = new JsonObject { ["heading"] = "Home", ["slug"] = "home" },
        })).Entry.Id;
        await source.ExecuteAsync(new PublishEntry { Entry = main });
        await source.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await source.ExecuteAsync(new GetSyncChanges { Limit = 500 })).Items.Count(i => i.Live) < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's feed shows both pages");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        var sourceToken = (await source.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "CLI sync", Scopes = ["content:read"] })).Secret;
        await using var target = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
            ["Aronia:Sync:Sources:prod:Token"] = sourceToken,
            ["Aronia:Sync:PageSize"] = "1",
            ["Aronia:Access:Grants:main@example.com:Roles:0"] = "editor",
            ["Aronia:Access:Grants:main@example.com:Site"] = "main",
        });
        // The source's first page is docs-only: one pull leaves it open in a pending sync changeset the main reader doesn't see.
        var pending = await target.ExecuteAsync(new SyncPull { Source = "prod" });
        Assert.True(pending.More);
        Assert.NotNull(pending.Changeset);
        var readerToken = await target.Services.IssueUserTokenAsync("main@example.com", "Main editor", ["content:read", "content:write", "content:publish", "content:delete"],
            TestContext.Current.CancellationToken);
        using var cli = new CliSession(target);
        cli.Variables["ARONIA_TOKEN"] = readerToken;
        var refused = await cli.RunAsync("sync", "pull", "--from", "prod");
        Assert.NotEqual(0, refused.Exit);
        Assert.Equal("conflict", (string?)refused.Problem["code"]);
        Assert.Equal("syncChangesetWaiting", (string?)refused.Problem["reason"]);
        Assert.Contains("publish or abandon", (string?)refused.Problem["hint"], StringComparison.Ordinal);
        var text = refused.Out + refused.Error;
        Assert.DoesNotContain(pending.Changeset!.Value.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain(docs.ToString(), text, StringComparison.Ordinal);
        Assert.DoesNotContain("docs", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sync_push_reports_an_unseen_pending_changeset_as_a_failure()
    {
        await using var source = await SampleHost.StartAsync();
        var docs = (await source.ExecuteAsync(new CreateEntry
        {
            Type = "docPage", Site = "docs", Fields = new JsonObject { ["heading"] = "Help", ["slug"] = "help" },
        })).Entry.Id;
        await source.ExecuteAsync(new PublishEntry { Entry = docs });
        var main = (await source.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage", Site = "main", Fields = new JsonObject { ["heading"] = "Home", ["slug"] = "home" },
        })).Entry.Id;
        await source.ExecuteAsync(new PublishEntry { Entry = main });
        await source.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await source.ExecuteAsync(new GetSyncChanges { Limit = 500 })).Items.Count(i => i.Live) < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's feed shows both pages");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        await using var target = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sync:PushFrom:0"] = "development",
            ["Aronia:Access:Grants:main@example.com:Roles:0"] = "editor",
            ["Aronia:Access:Grants:main@example.com:Site"] = "main",
        });
        var firstPage = await source.ExecuteAsync(new GetSyncChanges { Limit = 1 });
        Assert.Equal(docs, Assert.Single(firstPage.Items).Entry);
        Assert.True(firstPage.More);
        var pending = await target.ExecuteAsync(new SyncPush { Changes = firstPage });
        Assert.NotNull(pending.Changeset);
        var sourceToken = (await source.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "CLI push source", Scopes = ["content:read"] })).Secret;
        var readerToken = await target.Services.IssueUserTokenAsync("main@example.com", "Main editor", ["content:read", "content:write", "content:publish", "content:delete"],
            TestContext.Current.CancellationToken);

        var home = Directory.CreateTempSubdirectory("aronia-cli-push-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(home, "aronia.json"), """
                {"environments":{"local":{"url":"http://source.example"},"target":{"url":"http://target.example"}}}
                """);
            var variables = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ARONIA_CONFIG_DIR"] = Path.Combine(home, "config"), ["HOME"] = home, ["ARONIA_AGENT"] = "0",
            };
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var context = new Aronia.Cli.CliContext
            {
                Out = stdout, Error = stderr, IsTerminal = false, IsInteractive = false, In = TextReader.Null, WorkingDirectory = home,
                CreateHttpHandler = () => new RoutingHandler(source.CreateHandler(), target.CreateHandler()),
                GetEnvironmentVariable = name => variables.GetValueOrDefault(name),
                ProcessPath = "/usr/local/bin/aronia",
                Delay = (_, _) => Task.CompletedTask,
                OpenBrowser = _ => false,
            };
            var credentials = new CredentialStore(context);
            await credentials.SaveAsync(new Uri("http://source.example"), false, new StoredToken { Token = sourceToken!, SavedAt = DateTimeOffset.UtcNow },
                TestContext.Current.CancellationToken);
            await credentials.SaveAsync(new Uri("http://target.example"), false, new StoredToken { Token = readerToken, SavedAt = DateTimeOffset.UtcNow },
                TestContext.Current.CancellationToken);
            var exit = await AroniaCli.RunAsync(["sync", "push", "--env", "local", "--to", "target"], context, TestContext.Current.CancellationToken);
            var line = stdout.ToString().Trim().Split('\n')[^1];
            var envelope = JsonNode.Parse(line)!.AsObject();
            Assert.NotEqual(0, exit);
            Assert.Equal("conflict", (string?)envelope["error"]!["code"]);
            Assert.Equal("syncChangesetWaiting", (string?)envelope["error"]!["reason"]);
            var text = stdout.ToString() + stderr;
            Assert.DoesNotContain(pending.Changeset!.Value.ToString(), text, StringComparison.Ordinal);
            Assert.DoesNotContain(docs.ToString(), text, StringComparison.Ordinal);
            Assert.DoesNotContain("docs", text, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task Sync_pull_and_push_continue_through_a_zero_item_capped_page()
    {
        await using var source = await SampleHost.StartAsync(listen: true);
        var baseline = (await source.ExecuteAsync(new CreateEntry
        {
            Type = "docPage", Site = "docs", Fields = new JsonObject { ["heading"] = "Baseline", ["slug"] = "baseline" },
        })).Entry.Id;
        await source.ExecuteAsync(new PublishEntry { Entry = baseline });
        await source.WaitForEventsAsync(Ct);
        var token = (await source.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;

        await using var pulled = await SampleHost.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:old:Url"] = source.Address!.ToString(),
            ["Aronia:Sync:Sources:old:Token"] = token,
        });
        using var pullCli = new CliSession(pulled);
        await pullCli.LoginAsync();
        Assert.Equal("published", (string?)(await pullCli.RunAsync("sync", "pull", "--from", "old")).Ok().Data!["step"]);

        await using var pushed = await SampleHost.StartAsync(listen: true);
        using var pushCli = new CliSession(source);
        await File.WriteAllTextAsync(Path.Combine(pushCli.Home, "aronia.json"), new JsonObject
        {
            ["environments"] = new JsonObject
            {
                ["local"] = new JsonObject { ["url"] = source.Address!.ToString() },
                ["staging"] = new JsonObject { ["url"] = pushed.Address!.ToString() },
            },
        }.ToJsonString(), Ct);
        await pushCli.LoginAsync();
        (await pushCli.RunAsync("login", "--env", "staging")).Ok();
        Assert.Equal("published", (string?)(await pushCli.RunAsync("sync", "push", "--to", "staging", "--env", "local")).Ok().Data!["step"]);

        await InsertNoiseAsync(source, 11_000);
        var later = (await source.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage", Site = "main", Fields = new JsonObject { ["heading"] = "Later", ["slug"] = "later" },
        })).Entry.Id;
        await source.ExecuteAsync(new PublishEntry { Entry = later });
        await source.WaitForEventsAsync(Ct);

        Assert.Equal("published", (string?)(await pullCli.RunAsync("sync", "pull", "--from", "old")).Ok().Data!["step"]);
        (await pullCli.RunAsync("get", later.ToString(), "--env", "local")).Ok();
        Assert.Equal("published", (string?)(await pushCli.RunAsync("sync", "push", "--to", "staging", "--env", "local")).Ok().Data!["step"]);
        (await pushCli.RunAsync("get", later.ToString(), "--env", "staging")).Ok();
    }

    [Fact]
    public async Task Sync_push_fails_when_the_change_feed_does_not_move_on_while_more_is_true()
    {
        var (cli, source, target) = await PushSessionAsync();
        using var session = cli;
        await using var sourceHost = source;
        await using var targetHost = target;
        var entry = (await source.ExecuteAsync(new CreateEntry
        {
            Type = "docPage", Site = "docs", Fields = new JsonObject { ["heading"] = "Baseline", ["slug"] = "baseline" },
        })).Entry.Id;
        await source.ExecuteAsync(new PublishEntry { Entry = entry });
        await source.WaitForEventsAsync(Ct);
        Assert.Equal("published", (string?)(await cli.RunAsync("sync", "push", "--to", "staging", "--env", "local")).Ok().Data!["step"]);

        cli.WrapHandler = inner => new StalledChangesHandler(inner);
        var stalled = await cli.RunAsync("sync", "push", "--to", "staging", "--env", "local");
        Assert.NotEqual(0, stalled.Exit);
        Assert.Equal("internal", (string?)stalled.Problem["code"]);
        Assert.Equal("syncStalled", (string?)stalled.Problem["reason"]);
        Assert.Contains("sync.changes", (string?)stalled.Problem["message"], StringComparison.Ordinal);
    }

    /// <summary>Appends non-published events, which the change feed reads over without naming an entry.</summary>
    private static async Task InsertNoiseAsync(AroniaTestHost host, int count)
    {
        Assert.Equal(0, count % 100);
        const string actor = """'{"kind":"system","id":"system","client":null}'""";
        var rows = count / 100;
        await using var database = await TestDb.OpenAsync(host);
        await using var command = database.Command(TestDb.Either($$"""
            INSERT INTO aronia.events (id, type, retention, actor, payload, at)
            SELECT gen_random_uuid(), 'test.noise', 'audit', {{actor}}::jsonb, '{}'::jsonb, now()
            FROM generate_series(1, {{count}})
            """, $$"""
            WITH RECURSIVE a(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM a WHERE i < 100),
                           b(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM b WHERE i < {{rows}})
            INSERT INTO events (id, type, retention, actor, payload, at)
            SELECT uuidv7(), 'test.noise', 'audit', {{actor}}, '{}', strftime('%Y-%m-%dT%H:%M:%f000Z', 'now')
            FROM a CROSS JOIN b
            """));
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed class StalledChangesHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith("/sync/changes", StringComparison.Ordinal) == true
                && JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken)) is JsonObject body)
            {
                body["more"] = true;
                response.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }
            return response;
        }
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _source;
        private readonly HttpMessageInvoker _target;

        public RoutingHandler(HttpMessageHandler source, HttpMessageHandler target)
        {
            _source = new HttpMessageInvoker(source);
            _target = new HttpMessageInvoker(target);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            (request.RequestUri?.Host == "source.example" ? _source : _target).SendAsync(request, cancellationToken);
    }
}
