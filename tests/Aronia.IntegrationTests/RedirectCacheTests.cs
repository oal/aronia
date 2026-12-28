using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Changesets;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// A manual redirect's changed answer carries the route tag its address's answer has (docs/spec/06-api.md#caching), so
/// purging by the event's tags drops what was kept there, on either storage.
/// </summary>
public sealed class RedirectCacheTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Redirect(string from, JsonObject? to, int? status = null, string site = "main")
    {
        var fields = new JsonObject { ["from"] = from, ["status"] = status };
        if (to is not null)
        {
            fields["to"] = to;
        }
        return new JsonObject { ["type"] = "redirect", ["site"] = site, ["fields"] = fields };
    }

    private static JsonObject Href(string href) => new() { ["kind"] = "external", ["href"] = href };

    private static IReadOnlyList<string> Tags(Reply reply) =>
        reply.Header("Cache-Tag")?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static async Task<HashSet<string>> EventTagsAsync(AroniaTestHost host, string entry, params string[] types)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(
            "SELECT cache_tags FROM aronia.events WHERE entry_id = $1::uuid AND type = ANY($2) ORDER BY position DESC LIMIT 1");
        command.Bind(entry);
        command.Bind(types);
        var tags = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        if (await reader.ReadAsync(Ct))
        {
            // Postgres gives the array, SQLite its JSON text (TestDb maps the column's array shape).
            if (reader.GetValue(0) is string[] array)
            {
                tags.UnionWith(array);
            }
            else if (reader.GetValue(0) is string json)
            {
                tags.UnionWith(JsonNode.Parse(json)!.AsArray().Select(n => (string)n!));
            }
        }
        return tags;
    }

    private static async Task AssertEventPurgesAsync(AroniaTestHost host, string entry, string tag, params string[] types)
    {
        var tags = await EventTagsAsync(host, entry, types);
        Assert.True(tags.Contains(tag), $"The event of {entry} carries no '{tag}': {string.Join(", ", tags.Order(StringComparer.Ordinal))}");
    }

    private static async Task AssertTagsAsync(AroniaTestHost host, Func<Task<Reply>> ask, string tag, string because)
    {
        var reply = await ask();
        Assert.True(Tags(reply).Contains(tag), $"{because}: '{tag}' is not among [{string.Join(", ", Tags(reply).Order(StringComparer.Ordinal))}] ({reply.Status}: {reply.Body?.ToJsonString()})");
    }

    private static async Task PatchAsync(AroniaTestHost host, string entry, JsonObject fields, string? changeset = null)
    {
        var body = new JsonObject { ["set"] = fields };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        (await host.Authoring.PatchJson($"entries/{entry}", body)).Expect(HttpStatusCode.OK);
    }

    private static async Task PublishAsync(AroniaTestHost host, string entry) =>
        (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);

    [Theory]
    [InlineData("/old", "exact")]
    [InlineData("/old/*", "prefix")]
    public async Task Publishing_changing_and_unpublishing_a_redirect_purges_its_addresses(string from, string kind)
    {
        await using var host = await Routes.StartAsync();
        var missing = from.EndsWith("/*", StringComparison.Ordinal) ? "/old/a" : "/old";
        await AssertTagsAsync(host, () => Routes.ResolveAsync(host, missing), "r:main:en", $"{kind} miss before publishing");
        var redirect = await Entries.CreateAsync(host, Redirect(from, Href("/first")));
        await PublishAsync(host, redirect);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.published");
        await AssertTagsAsync(host, () => Routes.ResolveAsync(host, missing), "r:main:en", $"{kind} redirect answer");

        // The target changes.
        await PatchAsync(host, redirect, new JsonObject { ["to"] = Href("/second") });
        await PublishAsync(host, redirect);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.published", "entry.moved");

        // The status changes.
        await PatchAsync(host, redirect, new JsonObject { ["status"] = 302 });
        await PublishAsync(host, redirect);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.published", "entry.moved");

        // Its from-path changes: both the old and the new address are purged, the new one having a kept miss.
        var movedTo = from.EndsWith("/*", StringComparison.Ordinal) ? "/new/*" : "/new";
        var movedAt = movedTo.EndsWith("/*", StringComparison.Ordinal) ? "/new/a" : "/new";
        await AssertTagsAsync(host, () => Routes.ResolveAsync(host, movedAt), "r:main:en", $"{kind} miss at the new address");
        await PatchAsync(host, redirect, new JsonObject { ["from"] = movedTo });
        await PublishAsync(host, redirect);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.published", "entry.moved");
        await AssertTagsAsync(host, () => Routes.ResolveAsync(host, movedAt), "r:main:en", $"{kind} redirect answer at the new address");

        // Its locale changes on a site whose paths name it: both locales are purged.
        var localized = await Entries.CreateAndPublishAsync(host, Redirect(from.EndsWith("/*", StringComparison.Ordinal) ? "/en/old/*" : "/en/old", Href("/en/first"), site: "docs"));
        await AssertEventPurgesAsync(host, localized, "r:docs:en", "entry.published");
        await PatchAsync(host, localized, new JsonObject { ["from"] = from.EndsWith("/*", StringComparison.Ordinal) ? "/nb/old/*" : "/nb/old" });
        await PublishAsync(host, localized);
        await AssertEventPurgesAsync(host, localized, "r:docs:en", "entry.published", "entry.moved");
        await AssertEventPurgesAsync(host, localized, "r:docs:nb", "entry.published", "entry.moved");

        // On a site with a host per locale it is fromLocale that changes: both locales are purged.
        await using var hosts = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<HostsSite>());
        var hosted = await Entries.CreateAndPublishAsync(hosts, Redirect("/old", Href("/first"), site: "hosts").With("fields",
            new JsonObject { ["from"] = "/old", ["fromLocale"] = "en", ["to"] = Href("/first") }));
        await AssertEventPurgesAsync(hosts, hosted, "r:hosts:en", "entry.published");
        await PatchAsync(hosts, hosted, new JsonObject { ["fromLocale"] = "nb" });
        await PublishAsync(hosts, hosted);
        await AssertEventPurgesAsync(hosts, hosted, "r:hosts:en", "entry.published", "entry.moved");
        await AssertEventPurgesAsync(hosts, hosted, "r:hosts:nb", "entry.published", "entry.moved");

        // Unpublishing, deleting and restoring it all carry its route tag.
        await AssertTagsAsync(host, () => Routes.ResolveAsync(host, missing), "r:main:en", $"{kind} kept redirect answer");
        (await host.Authoring.PostJson($"entries/{redirect}/unpublish")).Expect(HttpStatusCode.OK);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.unpublished");
        (await host.Authoring.PostJson($"entries/{redirect}/delete")).Expect(HttpStatusCode.OK);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.deleted");
        (await host.Authoring.PostJson($"entries/{redirect}/restore")).Expect(HttpStatusCode.OK);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.restored");
    }

    [Theory]
    [InlineData("/old", "exact")]
    [InlineData("/old/*", "prefix")]
    public async Task A_scheduled_or_changeset_redirect_change_purges_its_addresses(string from, string kind)
    {
        await using var host = await Routes.StartAsync();
        var redirect = await Entries.CreateAndPublishAsync(host, Redirect(from, Href("/first")));
        var missing = from.EndsWith("/*", StringComparison.Ordinal) ? "/old/a" : "/old";
        await AssertTagsAsync(host, () => Routes.ResolveAsync(host, missing), "r:main:en", $"{kind} redirect answer");

        // In a changeset, published at once.
        var changeset = await Cs.CreateAsync(host);
        await PatchAsync(host, redirect, new JsonObject { ["from"] = from.EndsWith("/*", StringComparison.Ordinal) ? "/changed/*" : "/changed", ["status"] = 302 }, changeset);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.published", "entry.moved");

        // Scheduled: the event is written when it comes due.
        var scheduled = await Cs.CreateAsync(host);
        await PatchAsync(host, redirect, new JsonObject { ["from"] = from, ["status"] = 308 }, scheduled);
        (await host.Authoring.PostJson($"changesets/{scheduled}/schedule",
            new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.published", "entry.moved");
    }

    [Fact]
    public async Task A_schema_plan_that_reroutes_the_redirect_type_purges_its_addresses()
    {
        await using var host = await Routes.StartAsync();
        var redirect = await Entries.CreateAndPublishAsync(host, Redirect("/old", Href("/first")));
        await AssertTagsAsync(host, () => Routes.ResolveAsync(host, "/old"), "r:main:en", "redirect answer");
        await SchemaPlanTests.PretendAppliedAsync(host, m => SchemaPlanTests.Type(m, "redirect")["route"] = new JsonObject { ["tokens"] = new JsonArray("literal:old") });
        await SchemaPlanTests.ApplyAsync(host);
        await AssertEventPurgesAsync(host, redirect, "r:main:en", "entry.moved");
    }
}
