using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.Hosting;
using Aronia.Operations.Changesets;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// An entry that went keeps the effective visibility it was last live with (docs/spec/09-security.md#visibility-m20), its parents' then
/// included, so the change feed and webhooks tell only those who could read it.
/// </summary>
public sealed class LastVisibilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> PageAsync(AroniaTestHost host, string slug, string? parent, string? visibility = null)
    {
        var body = Entries.LandingPage(slug, slug, site: "main", parent: parent);
        if (visibility is not null)
        {
            body["visibility"] = new JsonArray(visibility);
        }
        return await Entries.CreateAndPublishAsync(host, body);
    }

    private static async Task PostAsync(AroniaTestHost host, string entry, string action, JsonObject? body = null, string? changeset = null)
    {
        body ??= [];
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        (await host.Authoring.PostConfirmed($"entries/{entry}/{action}", body)).Expect(HttpStatusCode.OK);
    }

    private static JsonObject Visible(string to) => new() { ["visibility"] = new JsonArray(to) };

    private static async Task PublishAsync(AroniaTestHost host, string changeset) =>
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);

    private static async Task<string?> EffectiveAsync(AroniaTestHost host, string entry) =>
        await Database.ScalarTextAsync(host, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", entry);

    /// <summary>The feed's items from a cursor until <paramref name="marker"/> is named and the feed has ended, and the cursor there.</summary>
    private static async Task<(List<JsonNode> Items, string Next)> FeedAsync(AroniaTestHost host, string marker, string? since = null, string? token = null, int limit = 500,
        string site = "main")
    {
        await host.WaitForEventsAsync(Ct);
        var items = new List<JsonNode>();
        var start = since;
        while (true)
        {
            var feed = (await host.Query.GetJson($"feed?site={site}&limit={limit}{(since is null ? "" : "&since=" + Uri.EscapeDataString(since))}", r =>
            {
                if (token is not null)
                {
                    r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
            })).Expect(HttpStatusCode.OK).Json;
            items.AddRange(feed["items"]!.AsArray().Select(i => i!.DeepClone()));
            since = (string)feed["next"]!;
            if ((bool)feed["more"]!)
            {
                continue;
            }
            if (items.Any(i => (string?)i["id"] == marker))
            {
                return (items, since);
            }
            throw new InvalidOperationException($"The feed didn't name {marker} from {start ?? "the start"}; it named {items.Count} items.");
        }
    }

    private static string[] Of(IEnumerable<JsonNode> items, string kind) =>
        [.. items.Where(i => (string?)i["kind"] == kind).Select(i => (string)i["id"]!).Distinct().Order(StringComparer.Ordinal)];

    private static string[] Sorted(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];

    private static async Task<string> MemberTokenAsync(AroniaTestHost host, string site = "main") =>
        (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = site, ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;

    [Fact]
    public async Task However_a_page_goes_the_feed_names_it_only_to_readers_who_could_read_it_under_its_parents()
    {
        await using var host = await Hosts.StartAsync();
        var member = await MemberTokenAsync(host);
        var home = await PageAsync(host, "home", null);
        var members = await PageAsync(host, "members", home, "members");
        var unpublished = await PageAsync(host, "unpublished", members);
        var deleted = await PageAsync(host, "deleted", members);
        var inChangeset = await PageAsync(host, "in-changeset", members);
        var deletedInChangeset = await PageAsync(host, "deleted-in-changeset", members);
        var scheduled = await PageAsync(host, "scheduled", members);
        var restored = await PageAsync(host, "restored", members);
        var closed = await PageAsync(host, "closed", members);
        var closedChild = await PageAsync(host, "closed-child", closed);
        // Its parent opens, or moves out of the members' section, in the changeset that takes it down.
        var opening = await PageAsync(host, "opening", home, "members");
        var openingChild = await PageAsync(host, "opening-child", opening);
        var moving = await PageAsync(host, "moving", members);
        var movingChild = await PageAsync(host, "moving-child", moving);
        // Its parent closes, or moves into the section, in the changeset that takes it down: everyone could read it.
        var closing = await PageAsync(host, "closing", home);
        var closingChild = await PageAsync(host, "closing-child", closing);
        var entering = await PageAsync(host, "entering", home);
        var enteringChild = await PageAsync(host, "entering-child", entering);
        // Public when it went, for members when it came back.
        var returned = await PageAsync(host, "returned", home);
        var (_, since) = await FeedAsync(host, returned);

        await PostAsync(host, unpublished, "unpublish");
        await PostAsync(host, deleted, "delete");
        await PostAsync(host, restored, "delete");
        await PostAsync(host, restored, "restore");
        await PostAsync(host, returned, "unpublish");
        await PostAsync(host, returned, "move", new JsonObject { ["parent"] = members });
        (await host.Authoring.PostConfirmed($"entries/{returned}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);
        await PostAsync(host, inChangeset, "unpublish", changeset: changeset);
        await PostAsync(host, deletedInChangeset, "delete", changeset: changeset);
        await PostAsync(host, closedChild, "delete", changeset: changeset);
        await PostAsync(host, closed, "delete", changeset: changeset);
        await PostAsync(host, openingChild, "unpublish", changeset: changeset);
        await PostAsync(host, opening, "visibility", Visible("public"), changeset);
        await PostAsync(host, movingChild, "unpublish", changeset: changeset);
        await PostAsync(host, moving, "move", new JsonObject { ["parent"] = home, ["changeset"] = changeset });
        await PostAsync(host, closingChild, "unpublish", changeset: changeset);
        await PostAsync(host, closing, "visibility", Visible("members"), changeset);
        await PostAsync(host, enteringChild, "unpublish", changeset: changeset);
        await PostAsync(host, entering, "move", new JsonObject { ["parent"] = members, ["changeset"] = changeset });
        await PublishAsync(host, changeset);
        var later = await Cs.CreateAsync(host);
        await PostAsync(host, scheduled, "unpublish", changeset: later);
        (await host.Authoring.PostConfirmed($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);
        var marker = await PageAsync(host, "marker", home);

        string[] hidden = [unpublished, deleted, restored, inChangeset, deletedInChangeset, closed, closedChild, openingChild, movingChild, scheduled];
        foreach (var entry in hidden)
        {
            Assert.Equal((entry, "members"), (entry, await EffectiveAsync(host, entry)));
        }
        string[] everyones = [closing, closingChild, entering, enteringChild, returned];
        foreach (var limit in new[] { 500, 1 })
        {
            var (items, _) = await FeedAsync(host, marker, since, limit: limit);
            Assert.Equal(Sorted(everyones), Of(items, "remove"));
            Assert.DoesNotContain(items, i => hidden.Contains((string)i["id"]!));
        }
        var (seen, _) = await FeedAsync(host, marker, since, member);
        var (_, afterAll) = await FeedAsync(host, marker, since);
        Assert.Equal(Sorted([.. hidden, closingChild, enteringChild]), Of(seen, "remove"));

        // What is done to it while it is down doesn't make it one everyone could read.
        await PostAsync(host, members, "visibility", Visible("public"));
        await PostAsync(host, unpublished, "visibility", Visible("staff"));
        await PostAsync(host, unpublished, "visibility", Visible("public"));
        await PostAsync(host, unpublished, "delete");
        marker = await PageAsync(host, "marker-2", home);
        var (after, _) = await FeedAsync(host, marker, afterAll);
        Assert.DoesNotContain(after, i => hidden.Contains((string)i["id"]!));
        Assert.Equal("members", await EffectiveAsync(host, unpublished));

        // Published again under a public parent, it is everyone's.
        await PostAsync(host, scheduled, "publish");
        Assert.Equal("public", await EffectiveAsync(host, scheduled));
        Assert.Contains(scheduled, Of((await FeedAsync(host, scheduled, since)).Items, "upsert"));
    }

    [Fact]
    public async Task A_locale_taken_down_is_told_to_those_who_could_read_it_and_the_last_one_leaves_the_visibility()
    {
        await using var host = await Hosts.StartAsync();
        var member = await MemberTokenAsync(host, "docs");
        var (author, root) = await Entries.DocsRootAsync(host);
        var body = Entries.Article("section", "Section", author, parent: root);
        body["visibility"] = new JsonArray("members");
        var section = await Entries.CreateAndPublishAsync(host, body);
        async Task NorwegianAsync(string id)
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["heading"] = "Norsk", ["slug"] = "norsk-" + id[^6..] } })).Expect(HttpStatusCode.OK);
            await PostAsync(host, id, "publish");
        }
        async Task<string> BothAsync(string slug, string parent)
        {
            var id = await Entries.CreateAndPublishAsync(host, Entries.Article(slug, slug, author, parent: parent));
            await NorwegianAsync(id);
            return id;
        }
        await NorwegianAsync(root);
        await NorwegianAsync(section);
        var inside = await BothAsync("inside", section);
        var outside = await BothAsync("outside", root);
        var (_, since) = await FeedAsync(host, outside, site: "docs");

        foreach (var locale in new[] { "nb", "en" })
        {
            await PostAsync(host, inside, "unpublish", new JsonObject { ["locales"] = new JsonArray(locale) });
            await PostAsync(host, outside, "unpublish", new JsonObject { ["locales"] = new JsonArray(locale) });
            Assert.Equal("members", await EffectiveAsync(host, inside));
            var marker = await Entries.CreateAndPublishAsync(host, Entries.Author("Marker " + locale));
            var (items, _) = await FeedAsync(host, marker, since, site: "docs");
            Assert.DoesNotContain(items, i => (string?)i["id"] == inside);
            Assert.Contains(items, i => (string?)i["id"] == outside && (string?)i["kind"] == "remove" && (string?)i["locale"] == locale);
            (items, _) = await FeedAsync(host, marker, since, member, site: "docs");
            Assert.Contains(items, i => (string?)i["id"] == inside && (string?)i["kind"] == "remove" && (string?)i["locale"] == locale);
        }
    }

    [Fact]
    public async Task A_changed_minimum_leaves_what_went_with_the_visibility_it_was_last_live_with()
    {
        await using var host = await Hosts.StartAsync();
        var gone = await Entries.CreateAndPublishAsync(host, Entries.Author("Gone"));
        var live = await Entries.CreateAndPublishAsync(host, Entries.Author("Live"));
        // As an older manifest, where authors were for members only, left them.
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET effective_visibility = 'members' WHERE type = 'author'");
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE type = 'author'");
        await PostAsync(host, gone, "unpublish");
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET effective_visibility = 'members' WHERE type = 'author'");
        await SchemaPlanTests.PretendAppliedAsync(host, m => SchemaPlanTests.Type(m, "author")["visibility"] = new JsonArray("members"));
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);

        Assert.Equal("public", await EffectiveAsync(host, live));
        Assert.Equal("members", await EffectiveAsync(host, gone));
        await PostAsync(host, gone, "delete");
        var marker = await Entries.CreateAndPublishAsync(host, Entries.Author("Marker"));
        var (items, _) = await FeedAsync(host, marker);
        Assert.DoesNotContain(items, i => (string?)i["id"] == gone);
        Assert.Contains(live, Of(items, "upsert"));
    }

    [Fact]
    public async Task A_visibility_change_that_doesnt_say_what_it_was_keeps_the_remove()
    {
        await using var host = await Hosts.StartAsync();
        var home = await PageAsync(host, "home", null);
        var told = await PageAsync(host, "told", home, "members");
        var untold = await PageAsync(host, "untold", home, "members");
        await PostAsync(host, told, "visibility", Visible("staff"));
        await PostAsync(host, untold, "visibility", Visible("staff"));
        // As a host that didn't write the property left it.
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.events SET payload = payload - 'previous' WHERE type = 'entry.visibilityChanged' AND entry_id = $1",
            "UPDATE events SET payload = json_remove(payload, '$.previous') WHERE type = 'entry.visibilityChanged' AND entry_id = $1"), Guid.Parse(untold));
        var marker = await PageAsync(host, "marker", home);

        var (items, _) = await FeedAsync(host, marker);
        Assert.Equal([untold], Of(items, "remove"));
        Assert.DoesNotContain(items, i => (string?)i["id"] == told);
    }

    [Fact]
    public async Task A_public_webhook_sends_ids_only_for_a_page_that_went_from_a_members_section()
    {
        await using var host = await Hosts.StartAsync();
        var home = await PageAsync(host, "home", null);
        var members = await PageAsync(host, "members", home, "members");
        string[] inside = [await PageAsync(host, "inside", members), await PageAsync(host, "inside-2", members)];
        var open = await PageAsync(host, "open", home);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "public index", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.unpublished", "entry.deleted"),
            ["include"] = "document", ["visibility"] = "public",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        await PostAsync(host, inside[0], "unpublish");
        await PostAsync(host, inside[1], "delete");
        await PostAsync(host, open, "unpublish");

        await host.WaitForEventsAsync(Ct);
        var deliveries = new List<JsonObject>();
        for (var attempt = 0; attempt < 300 && !deliveries.Any(d => (string?)d["entryId"] == open); attempt++)
        {
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            deliveries = [.. (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => (JsonObject)d!["payload"]!["data"]!)];
            await Task.Delay(50, Ct);
        }
        foreach (var entry in inside)
        {
            var data = Assert.Single(deliveries, d => (string?)d["entryId"] == entry);
            Assert.Null(data["payload"]);
            Assert.Empty(data["cacheTags"]!.AsArray());
            Assert.Equal("[[\"members\"]]", data["visibility"]!.ToJsonString());
        }
        Assert.NotNull(deliveries.First(d => (string?)d["entryId"] == open)["payload"]);
    }

    /// <summary>A group can go although a page that was taken down was last live for it; its rename reaches that page too.</summary>
    [Fact]
    public async Task What_went_holds_no_group_but_follows_its_rename()
    {
        await using var host = await Hosts.StartAsync();
        var home = await PageAsync(host, "home", null);
        var section = await PageAsync(host, "section", home, "staff");
        var page = await PageAsync(host, "page", section);
        async Task<Guid[]> NamingAsync(bool takenDown)
        {
            await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
            return [.. (await session.Content.GetEntriesNamingGroupAsync("staff", 10, takenDown, Ct)).Entries];
        }
        Assert.Contains(Guid.Parse(page), await NamingAsync(false));
        await PostAsync(host, page, "unpublish");
        await PostAsync(host, section, "visibility", Visible("public"));
        Assert.Empty(await NamingAsync(false));
        Assert.Equal([Guid.Parse(page)], await NamingAsync(true));
    }

    /// <summary>
    /// A page nobody reads any more, whether it was taken down whole or its last locale was, is compared with the visibility it was
    /// last live with: publishing it where more readers read it widens it, as moving a live page does.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Publishing_again_where_more_readers_read_needs_the_right_to_widen(bool byLocale, bool moved)
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:publisher:0"] = "content.read", ["Aronia:Access:Roles:publisher:1"] = "content.write", ["Aronia:Access:Roles:publisher:2"] = "content.publish",
        });
        var (author, root) = await Entries.DocsRootAsync(host);
        var body = Entries.Article("section", "Section", author, parent: root);
        body["visibility"] = new JsonArray("members");
        var section = await Entries.CreateAndPublishAsync(host, body);
        var inside = await Entries.CreateAndPublishAsync(host, Entries.Article("inside", "Inside", author, parent: section));
        var live = await Entries.CreateAndPublishAsync(host, Entries.Article("live", "Live", author, parent: section));
        var secret = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Publisher", ["roles"] = new JsonArray("publisher"), ["scopes"] = new JsonArray("content:read", "content:write", "content:publish"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var publisher = host.CreateAuthoringClient(secret);

        await PostAsync(host, inside, "unpublish", byLocale ? new JsonObject { ["locales"] = new JsonArray("en") } : null);
        if (moved)
        {
            await PostAsync(host, inside, "move", new JsonObject { ["parent"] = root });
            // A live page moved out of the section does need it.
            var refused = await publisher.PostJson($"entries/{live}/move", new JsonObject { ["parent"] = root });
            Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        }
        else
        {
            await PostAsync(host, section, "visibility", Visible("public"));
        }
        Assert.Equal("members", await EffectiveAsync(host, inside));

        (await publisher.PostJson($"entries/{inside}/publish", new JsonObject())).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal("members", await EffectiveAsync(host, inside));
        await PostAsync(host, inside, "publish");
        Assert.Equal("public", await EffectiveAsync(host, inside));
    }

    /// <summary>The feed read after a deploy renames a group still tells its readers of what the group lost before it, and only them.</summary>
    [Fact]
    public async Task A_group_renamed_since_a_page_was_narrowed_is_still_told()
    {
        EditedModel.Use(m =>
        {
            var group = m["visibilityGroups"]!.AsArray().Single(g => (string?)g!["key"] == "members")!.AsObject();
            group["key"] = "subscribers";
            group.Remove("renamedFrom");
            NameSubscribers(m);
        });
        await using var host = await EditedModel.StartAsync();
        var home = await PageAsync(host, "home", null);
        var narrowed = await PageAsync(host, "narrowed", home, "subscribers");
        await PostAsync(host, narrowed, "visibility", Visible("staff"));

        EditedModel.Use(_ => { });
        await using var after = await host.RestartAsync();
        await SchemaPlanTests.ApplyAsync(after, allowDestructive: true);
        var member = await MemberTokenAsync(after);
        var marker = await PageAsync(after, "marker", home);

        Assert.Contains(narrowed, Of((await FeedAsync(after, marker, token: member)).Items, "remove"));
        Assert.DoesNotContain((await FeedAsync(after, marker)).Items, i => (string?)i["id"] == narrowed);
        Assert.Equal(0, await Database.ScalarAsync(after, "SELECT count(*) FROM aronia.events WHERE type = 'entry.visibilityChanged' AND CAST(payload AS text) LIKE '%subscribers%'"));
    }

    private static void NameSubscribers(JsonNode? node)
    {
        if (node is JsonArray list)
        {
            foreach (var item in list)
            {
                NameSubscribers(item);
            }
        }
        else if (node is JsonObject o)
        {
            foreach (var (key, value) in o.ToList())
            {
                if (key == "visibility" && value is JsonArray names)
                {
                    o[key] = new JsonArray([.. names.Select(n => (JsonNode)((string?)n == "members" ? "subscribers" : (string)n!))]);
                }
                else
                {
                    NameSubscribers(value);
                }
            }
        }
    }
}
