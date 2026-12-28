using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.IntegrationTests.Reading;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Sync;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>An operation takes a renamed field's earlier key (<c>RenamedFrom</c>) as the field it is, as <c>entries.update</c> does.</summary>
public sealed class RenamedFieldOperationsTests
{
    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>());

    [Fact]
    public async Task AddLocale_refuses_an_invariant_field_named_by_its_earlier_key_as_it_does_by_its_current_key()
    {
        await using var host = await StartAsync();
        var author = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "person",
            ["fields"] = new JsonObject { ["name"] = "Kari" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var essay = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "essay",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["author"] = author },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        var current = (await host.Authoring.PostJson($"entries/{essay}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["publishedOn"] = "2027-04-01" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/fields/publishedOn", (string?)current["errors"]![0]!["pointer"]);
        Assert.Equal("Not a localized field", (string?)current["errors"]![0]!["message"]);

        var earlier = (await host.Authoring.PostJson($"entries/{essay}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["date"] = "2027-04-01" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/fields/publishedOn", (string?)earlier["errors"]![0]!["pointer"]);
        Assert.Equal("Not a localized field", (string?)earlier["errors"]![0]!["message"]);
        Assert.Equal((string?)current["detail"], (string?)earlier["detail"]);
        Assert.Equal((string?)current["title"], (string?)earlier["title"]);
    }

    [Fact]
    public async Task AddLocale_stores_a_localized_field_named_by_its_earlier_key()
    {
        await using var host = await StartAsync();
        var entry = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "sorted",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["heading"] = "Hei" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        var added = (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["blurb"] = "Dekk" },
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Dekk", (string?)added["entry"]!["fields"]!["deck"]);
    }

    [Fact]
    public async Task Both_names_in_a_sync_item_let_the_last_win_when_the_losing_value_points_to_a_missing_entry()
    {
        await using var source = await StartAsync();
        await using var target = await StartAsync();
        var author = (string)(await source.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "person",
            ["fields"] = new JsonObject { ["name"] = "Kari" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await source.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var essay = (string)(await source.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "essay",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["author"] = author },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await source.Authoring.PostJson($"entries/{essay}/publish")).Expect(HttpStatusCode.OK);
        await source.WaitForEventsAsync(TestContext.Current.CancellationToken);

        var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        var item = page.Items.Single(i => i.Entry == Guid.Parse(essay));
        var values = item.Invariant!.DeepClone().AsObject();
        var valid = values["author"]!.DeepClone();
        values["author"] = new JsonObject { ["id"] = Guid.NewGuid().ToString() };
        values["writer"] = valid;
        page = page with { Items = [.. page.Items.Select(i => i.Entry == Guid.Parse(essay) ? i with { Invariant = values } : i)] };
        var results = new List<SyncResult> { await target.ExecuteAsync(new SyncPush { Changes = page }) };
        while (results[^1].More)
        {
            results.Add(await target.ExecuteAsync(new SyncPush { Changes = page with { Items = [], Since = page.Next }, Finish = true }));
        }
        Assert.Empty(results.SelectMany(r => r.Conflicts));
        Assert.Equal("published", results[^1].Step);
        var read = (await target.Query.GetJson($"entries/{essay}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json;
        var fields = read["entry"]?["fields"] ?? read["fields"];
        Assert.Equal(author, (string?)fields!["author"]!["id"]);
    }

    [Fact]
    public async Task AddLocale_ignores_a_computed_value_whose_key_a_renamed_field_had_before()
    {
        await using var host = await StartAsync();
        var entry = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "captioned",
            ["fields"] = new JsonObject { ["heading"] = "Home", ["label"] = "Real label" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        var added = (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Hjem", ["caption"] = "Computed: Home" },
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Hjem", (string?)added["entry"]!["fields"]!["heading"]);
        Assert.Equal("Real label", (string?)added["entry"]!["fields"]!["label"]);
    }

    [Fact]
    public async Task AddLocale_refuses_a_path_in_an_invariant_field_by_its_earlier_key_when_a_computed_value_has_that_key_now()
    {
        await using var host = await StartAsync();
        var entry = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "captioned",
            ["fields"] = new JsonObject { ["heading"] = "Home" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        var refused = (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Hjem", ["meta.line"] = "Sent" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/fields/info.line", (string?)refused["errors"]![0]!["pointer"]);
    }

    [Theory]
    [InlineData("localInfo.line")]
    [InlineData("localMeta.line")]
    public async Task Update_forks_the_localized_part_for_a_path_by_either_key_when_a_computed_value_has_the_earlier_one_now(string path)
    {
        await using var host = await StartAsync();
        var entry = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "captioned",
            ["fields"] = new JsonObject { ["heading"] = "Home" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Notes" });

        var updated = await host.ExecuteAsync(new UpdateEntry { Entry = Guid.Parse(entry), Changeset = changeset.Id, Set = new JsonObject { [path] = "Sent" } });
        Assert.Equal(["heading", "localInfo"], updated.Draft!.ChangedFields.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Sync_ignores_a_computed_value_whose_key_a_renamed_field_had_before()
    {
        await using var source = await StartAsync();
        await using var target = await StartAsync();
        var entry = (string)(await source.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "captioned",
            ["fields"] = new JsonObject { ["heading"] = "Home", ["label"] = "Real label" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await source.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
        await source.WaitForEventsAsync(TestContext.Current.CancellationToken);

        var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        var values = page.Items.Single(i => i.Entry == Guid.Parse(entry)).Invariant!.DeepClone().AsObject();
        Assert.Equal("Real label", (string?)values["label"]);
        values.Remove("caption");
        values["caption"] = "Computed: Home";
        page = page with { Items = [.. page.Items.Select(i => i.Entry == Guid.Parse(entry) ? i with { Invariant = values } : i)] };
        var results = new List<SyncResult> { await target.ExecuteAsync(new SyncPush { Changes = page }) };
        while (results[^1].More)
        {
            results.Add(await target.ExecuteAsync(new SyncPush { Changes = page with { Items = [], Since = page.Next }, Finish = true }));
        }
        Assert.Empty(results.SelectMany(r => r.Conflicts));
        Assert.Equal("published", results[^1].Step);
        Assert.Equal("Real label", await Database.ScalarTextAsync(target, "SELECT data->>'label' FROM aronia.versions WHERE entry_id = $1 AND locale = ''", Guid.Parse(entry)));
    }

    [Fact]
    public async Task Scrubbing_covers_personal_data_given_under_its_earlier_name()
    {
        await using var source = await AroniaTestHost.StartAsync<ReadingModel>(cms => cms.AddSite<ReadingSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: true);
        var person = (string)(await source.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "person",
            ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = "kari@example.com" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await source.Authoring.PostJson($"entries/{person}/publish")).Expect(HttpStatusCode.OK);
        await source.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        var item = page.Items.Single(i => i.Entry == Guid.Parse(person));
        var cases = new (string Name, JsonObject Values)[]
        {
            ("earlier name alone", WithEmail(new JsonObject { ["oldEmail"] = "old@example.com" })),
            ("earlier then current name", WithEmail(new JsonObject { ["oldEmail"] = "old@example.com", ["email"] = "current@example.com" })),
            ("current then earlier name", WithEmail(new JsonObject { ["email"] = "current@example.com", ["oldEmail"] = "old@example.com" })),
        };
        foreach (var (name, values) in cases)
        {
            var flaky = new SyncTests.FlakySource
            {
                Answer = page with { Items = [.. page.Items.Select(i => i.Entry == Guid.Parse(person) ? i with { Invariant = values } : i)] },
            };
            await using var target = await SyncTargetAsync(source, flaky);
            var steps = await PullAsync(target);
            Assert.True((string?)steps[^1]["step"] == "published", $"{name}: {string.Join("\n", steps.Select(s => s.ToJsonString()))}");
            Assert.Empty(steps.SelectMany(s => s["conflicts"]!.AsArray()));
            Assert.Null(await Database.ScalarTextAsync(target, "SELECT data->>'email' FROM aronia.versions WHERE entry_id = $1 AND locale = ''", Guid.Parse(person)));
        }

        JsonObject WithEmail(JsonObject emailKeys)
        {
            var copy = item.Invariant!.DeepClone().AsObject();
            copy.Remove("email");
            foreach (var (key, value) in emailKeys)
            {
                copy[key] = value?.DeepClone();
            }
            return copy;
        }
    }

    private static async Task<AroniaTestHost> SyncTargetAsync(AroniaTestHost source, SyncTests.FlakySource flaky)
    {
        var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString(),
            ["Aronia:Sync:Sources:prod:Token"] = token,
        };
        return await AroniaTestHost.StartAsync<ReadingModel>(cms =>
        {
            cms.AddSite<ReadingSite>();
            cms.Services.AddSingleton<ISyncSourceClient>(sp => flaky.Wrap(new HttpSyncSourceClient(sp.GetRequiredService<SyncOptions>(), sp.GetService<Aronia.Operations.HostInfo>())));
        }, configuration: configuration);
    }

    private static async Task<List<JsonObject>> PullAsync(AroniaTestHost target)
    {
        var steps = new List<JsonObject>();
        for (var i = 0; i < 50; i++)
        {
            var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod", ["scrub"] = true })).Expect(HttpStatusCode.OK).Json;
            steps.Add(step);
            if ((bool?)step["more"] != true)
            {
                return steps;
            }
        }
        throw new InvalidOperationException("sync.pull didn't finish");
    }
}
