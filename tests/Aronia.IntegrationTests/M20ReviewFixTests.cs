using System.Net;
using System.Text.Json.Nodes;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Operations.Tokens;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// The fixes from the review of M20 (entry and field visibility, docs/spec/09-security.md, "Verification fixes (M20
/// review)"): each test failed before its fix.
/// </summary>
public sealed class M20ReviewFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A role that writes and publishes but may not change who reads content (no content.visibility).</summary>
    private static readonly Dictionary<string, string?> PublisherRole = new()
    {
        ["Aronia:Access:Roles:publisher:0"] = "content.read",
        ["Aronia:Access:Roles:publisher:1"] = "content.write",
        ["Aronia:Access:Roles:publisher:2"] = "content.publish",
    };

    private static async Task<HttpClient> PublisherAsync(AroniaTestHost host)
    {
        var secret = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Publisher", ["roles"] = new JsonArray("publisher"),
            ["scopes"] = new JsonArray("content:read", "content:write", "content:publish"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        return host.CreateAuthoringClient(secret);
    }

    private static Task<long> TaggedAsync(AroniaTestHost host, string type, string entry, string tag) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = $1 AND entry_id = $2::uuid AND $3 = ANY(cache_tags)", type, entry, tag);

    private static async Task<string> EffectiveAsync(AroniaTestHost host, string entry) =>
        (await Database.ScalarTextAsync(host, "SELECT effective_visibility FROM aronia.entries WHERE id = $1::uuid", entry))!;

    private static JsonObject Related(string target) => new() { ["related"] = target };

    /// <summary>
    /// Narrowing an entry purged its own responses, its type's listings and (for tree pages) the trees, but not the
    /// responses of entries that reference it, which kept showing its title and URL to everyone: publishing tags a
    /// referrer only when the stub changes, and visibility isn't in the stub. A visibility change now purges the entries
    /// whose published values reference it, for the entry and for every page under it that narrows with it, and a
    /// changeset's publish carries those tags (and the routes') on its own event, the one revalidation reads.
    /// </summary>
    [Fact]
    public async Task Narrowing_an_entry_purges_the_responses_of_entries_that_reference_it()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var target = await Entries.CreateAndPublishAsync(host, Entries.Article("target", "Target", author, parent: root));
        var referrer = await Entries.CreateAndPublishAsync(host, Entries.Article("referrer", "Referrer", author, parent: root, extra: Related(target)));
        (await host.Authoring.PostJson($"entries/{target}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await TaggedAsync(host, "entry.visibilityChanged", target, $"e:{referrer}"));
        Assert.Equal(1, await TaggedAsync(host, "entry.visibilityChanged", target, "x:docs"));

        // A page under a section that narrows: its referrer is purged with it.
        var section = await Entries.CreateAndPublishAsync(host, Entries.Article("section", "Section", author, parent: root));
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: section));
        var childReferrer = await Entries.CreateAndPublishAsync(host, Entries.Article("child-referrer", "Child referrer", author, parent: root, extra: Related(child)));
        (await host.Authoring.PostJson($"entries/{section}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        Assert.Equal("members", await EffectiveAsync(host, child));
        Assert.Equal(1, await TaggedAsync(host, "entry.visibilityChanged", child, $"e:{childReferrer}"));
        Assert.Equal(1, await TaggedAsync(host, "entry.visibilityChanged", child, "x:docs"));

        // Through a changeset: its own event carries the referrers' tags and the visibility change's listings and routes.
        var other = await Entries.CreateAndPublishAsync(host, Entries.Article("other", "Other", author, parent: root));
        var otherReferrer = await Entries.CreateAndPublishAsync(host, Entries.Article("other-referrer", "Other referrer", author, parent: root, extra: Related(other)));
        var cs = await Cs.CreateAsync(host, "Members only");
        (await host.Authoring.PostJson($"entries/{other}/visibility", new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        foreach (var tag in new[] { $"e:{otherReferrer}", "l:docs:article:en", "r:docs:en" })
        {
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'changeset.published' AND changeset_id = $1::uuid AND $2 = ANY(cache_tags)",
                Guid.Parse(cs), tag));
        }
    }

    /// <summary>
    /// A type's minimum changing recomputes its entries' effective visibility: the referrers' responses are purged there
    /// too.
    /// </summary>
    [Fact]
    public async Task A_types_minimum_changing_purges_the_referrers_too()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var target = await Entries.CreateAndPublishAsync(host, Entries.Article("target", "Target", author, parent: root));
        var holder = await Entries.CreateAndPublishAsync(host, Entries.Article("holder", "Holder", author, parent: root, extra: Related(target)));
        // As an older manifest, where articles were for members only, left them.
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET effective_visibility = 'members' WHERE type = 'article'");
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE type = 'article'");
        await SchemaPlanTests.PretendAppliedAsync(host, m => SchemaPlanTests.Type(m, "article")["visibility"] = new JsonArray("members"));
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);
        Assert.Equal("public", await EffectiveAsync(host, target));
        Assert.Equal(1, await TaggedAsync(host, "entry.visibilityChanged", target, $"e:{holder}"));
    }

    /// <summary>
    /// A field gaining a visibility left out of some readers' answers purged nothing: the schema step only dropped
    /// search documents, so a CDN kept serving the field to everyone. The step purges the type's responses now, in every
    /// site (<c>s:{site}</c> and the type's listings).
    /// </summary>
    [Fact]
    public async Task A_field_gaining_a_visibility_purges_the_types_responses()
    {
        await using var host = await Hosts.StartAsync();
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
            ((JsonObject)SchemaPlanTests.Type(m, "article")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "memberNote")!).Remove("visibility"));
        var step = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray()
            .Single(s => (string?)s!["kind"] == "alterField" && (string?)s["field"] == "memberNote")!;
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "purgeType" && (string?)a["type"] == "article");
        await SchemaPlanTests.ApplyAsync(host);
        foreach (var tag in new[] { "s:docs", "s:main", "x:docs", "x:main", "l:docs:article:en", "l:docs:article:nb" })
        {
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND $1 = ANY(cache_tags)", tag));
        }
    }

    /// <summary>
    /// A visibility group's rename tagged its event <c>s:{site}</c> alone; the routes listing and trees carry
    /// <c>r:</c> tags only, so they are named too (as a content reset does).
    /// </summary>
    [Fact]
    public async Task A_group_rename_purges_the_sites_routes_and_trees_too()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var body = Entries.Article("inside", "Inside", author, parent: root);
        body["visibility"] = new JsonArray("members");
        var inside = await Entries.CreateAndPublishAsync(host, body);
        await Database.ExecuteAsync(host, "UPDATE aronia.entries SET visibility = 'subscribers', effective_visibility = 'subscribers' WHERE id = $1::uuid", inside);
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'subscribers' WHERE entry_id = $1::uuid", inside);
        await SchemaPlanTests.PretendAppliedAsync(host, m =>
        {
            var group = (JsonObject)m["visibilityGroups"]!.AsArray().Single(g => (string?)g!["key"] == "members")!;
            group["key"] = "subscribers";
            group.Remove("renamedFrom");
        });
        await SchemaPlanTests.ApplyAsync(host);
        foreach (var tag in new[] { "s:docs", "s:main", "x:docs", "x:main", "r:docs:en", "r:docs:nb", "r:main:en" })
        {
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied' AND $1 = ANY(cache_tags)", tag));
        }
    }

    /// <summary>
    /// A routed page outside the tree (an article mounted under the journal) changing visibility didn't purge
    /// <c>r:{site}:{locale}</c>, the routes listing's only tag, so the listing kept naming a members-only page's path. Every
    /// routed page's visibility change names its site's routes now.
    /// </summary>
    [Fact]
    public async Task A_routed_page_outside_the_tree_purges_the_routes_listing()
    {
        await using var host = await SampleContent.StartAsync();
        var older = SampleContent.Id("older").ToString();
        (await host.Authoring.PostJson($"entries/{older}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await TaggedAsync(host, "entry.visibilityChanged", older, "r:main:en"));
    }

    private static readonly Dictionary<string, string?> HookRole = new()
    {
        ["Aronia:Access:Roles:hooks:0"] = "content.read",
        ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
    };

    private static async Task<List<JsonObject>> DeliveriesAsync(AroniaTestHost host, string webhook, Func<List<JsonObject>, bool> done)
    {
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await dispatcher.RunAsync(Ct);
            var items = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => (JsonObject)d!).Reverse().ToList();
            if (done(items))
            {
                return items;
            }
            Assert.True(DateTime.UtcNow < deadline, "the deliveries are dispatched");
            await Task.Delay(100, Ct);
        }
    }

    private static JsonObject Data(JsonObject delivery) => (JsonObject)delivery["payload"]!["data"]!;

    /// <summary>
    /// A <c>visibility: public</c> webhook withheld a restricted entry's document but sent the rest of the event as it
    /// was: its payload (a members-only page's routes, the paths it moved from, the fields a draft changed) and its cache
    /// tags. What the public doesn't read goes out with ids only now: no payload, no cache tags, the entry's visibility.
    /// </summary>
    [Fact]
    public async Task A_public_webhook_sends_ids_only_for_what_the_public_does_not_read()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: HookRole);
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var hook = new JsonObject
        {
            ["name"] = "public index", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published", "entry.visibilityChanged"),
            ["types"] = new JsonArray("article"), ["include"] = "document", ["visibility"] = "public",
        };
        var webhook = (string)(await host.Authoring.PostJson("webhooks", hook)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var open = await Entries.CreateAndPublishAsync(host, Entries.Article("open", "Open", author, parent: root));
        var body = Entries.Article("inside", "Inside", author, parent: root);
        body["visibility"] = new JsonArray("members");
        var inside = await Entries.CreateAndPublishAsync(host, body);
        var later = await Entries.CreateAndPublishAsync(host, Entries.Article("later", "Later", author, parent: root));
        (await host.Authoring.PostJson($"entries/{later}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);

        var items = await DeliveriesAsync(host, webhook, list => list.Any(d => (string?)Data(d)["entryId"] == later && (string?)d["type"] == "entry.visibilityChanged"));
        var openOne = Data(items.First(d => (string?)Data(d)["entryId"] == open));
        Assert.NotNull(openOne["payload"]);
        Assert.NotEmpty(openOne["cacheTags"]!.AsArray());
        foreach (var entry in new[] { inside, later })
        {
            foreach (var delivery in items.Where(d => (string?)Data(d)["entryId"] == entry))
            {
                var data = Data(delivery);
                Assert.Null(data["payload"]);
                Assert.Empty(data["cacheTags"]!.AsArray());
                Assert.Null(data["document"]);
                // Its nb delivery has no document anyway (it is published in en only).
                Assert.Equal((string?)data["locale"] == "en" ? WebhookDocuments.Withheld : WebhookDocuments.Gone, (string?)data["documentReason"]);
                Assert.Equal("[[\"members\"]]", data["visibility"]!.ToJsonString());
                Assert.DoesNotContain("/en/", data.ToJsonString(), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// Moving a page out of a members-only section into a public one makes its subtree public, but a move had no
    /// visibility rule: anyone who may move pages could publish members-only content that way, without
    /// <c>content.visibility</c> or the widening's confirmation, and a changeset's review didn't show it. A move that
    /// widens needs both now (in a changeset too), its dry run lists the pages, and the diff shows it as widening.
    /// </summary>
    [Fact]
    public async Task A_move_that_makes_pages_more_public_needs_content_visibility_and_confirming()
    {
        await using var host = await Hosts.StartAsync(PublisherRole);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var members = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("members", "Members", site: "main", parent: home));
        (await host.Authoring.PostJson($"entries/{members}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        var guide = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("guide", "Guide", site: "main", parent: members));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("page", "Page", site: "main", parent: guide));
        var open = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("open", "Open", site: "main", parent: home));
        Assert.Equal("members", await EffectiveAsync(host, page));
        using var publisher = await PublisherAsync(host);

        // Without content.visibility: refused, now and in a changeset. A move that widens nothing is still theirs to make.
        (await publisher.PostJson($"entries/{guide}/move?dryRun=true", new JsonObject { ["parent"] = open }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var cs = await Cs.CreateAsync(host, "Open the guide");
        (await publisher.PostJson($"entries/{guide}/move", new JsonObject { ["parent"] = open, ["changeset"] = cs }))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        var sibling = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("sibling", "Sibling", site: "main", parent: members));
        (await publisher.PostJson($"entries/{sibling}/move?dryRun=true", new JsonObject { ["parent"] = guide })).Expect(HttpStatusCode.OK);

        // With it: the dry run lists the pages that widen, and the confirm token is needed in a changeset too.
        var dry = (await host.Authoring.PostJson($"entries/{guide}/move?dryRun=true", new JsonObject { ["parent"] = open })).Expect(HttpStatusCode.OK);
        Assert.True((bool)dry.Json["visibility"]!["widens"]!);
        Assert.Equal([guide, page], dry.Json["visibility"]!["pages"]!.AsArray().Select(p => (string)p!["entry"]!).ToList());
        (await host.Authoring.PostJson($"entries/{guide}/move", new JsonObject { ["parent"] = open, ["changeset"] = cs }))
            .Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        (await host.Authoring.PostConfirmed($"entries/{guide}/move", new JsonObject { ["parent"] = open, ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        Assert.Equal("members", await EffectiveAsync(host, page));

        // The review shows it as widening; someone without content.visibility can't publish it.
        var diff = (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK).Json;
        var moved = diff["entries"]!.AsArray().Single(e => (string?)e!["entry"] == guide)!;
        Assert.True((bool)moved["visibility"]!["widens"]!);
        Assert.Equal(2, (int)moved["visibility"]!["count"]!);
        (await publisher.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("public", await EffectiveAsync(host, page));
        (await host.Query.GetJson($"entries/{page}?site=main")).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// A changeset recorded a visibility when it narrowed the entry; someone then narrowed the published entry further,
    /// and publishing the changeset made it wider again without anyone with <c>content.visibility</c> deciding it.
    /// Publishing checks against what is published now: a widening needs the permission, and the diff shows it.
    /// </summary>
    [Fact]
    public async Task A_recorded_visibility_that_has_become_wider_needs_content_visibility_to_publish()
    {
        await using var host = await Hosts.StartAsync(PublisherRole);
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("notes", "Notes", author, parent: root));
        var cs = await Cs.CreateAsync(host, "Members");
        (await host.Authoring.PostJson($"entries/{article}/visibility", new JsonObject { ["visibility"] = new JsonArray("members"), ["changeset"] = cs })).Expect(HttpStatusCode.OK);
        // Narrower since: staff only.
        (await host.Authoring.PostJson($"entries/{article}/visibility", new JsonObject { ["visibility"] = new JsonArray("staff") })).Expect(HttpStatusCode.OK);

        var diff = (await host.Authoring.GetJson($"changesets/{cs}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)diff["entries"]!.AsArray().Single(e => (string?)e!["entry"] == article)!["visibility"]!["widens"]!);
        using var publisher = await PublisherAsync(host);
        (await publisher.PostJson($"changesets/{cs}/publish")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal("staff", await EffectiveAsync(host, article));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("members", await EffectiveAsync(host, article));
    }

    /// <summary>
    /// A pushed page whose item is public carries no visibility, so <c>sync.push</c> asked for <c>content.visibility</c>
    /// only for items that carry one, while the step it plans makes a members-only entry here public. The permission is
    /// asked for whenever a planned step changes an entry's visibility.
    /// </summary>
    [Fact]
    public async Task A_push_that_makes_an_entry_public_needs_content_visibility()
    {
        await using var host = await Hosts.StartAsync(PublisherRole);
        var (author, root) = await Entries.DocsRootAsync(host);
        var notes = await Entries.CreateAndPublishAsync(host, Entries.Article("notes", "Notes", author, parent: root));
        // The feed trails the commits a moment (the consumer horizon).
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var changes = await host.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        while (!changes.Items.Any(i => i.Entry == Guid.Parse(notes)))
        {
            Assert.True(DateTime.UtcNow < deadline, "the change feed shows the article");
            await Task.Delay(50, Ct);
            changes = await host.ExecuteAsync(new GetSyncChanges { Limit = 500 });
        }
        Assert.All(changes.Items, i => Assert.Null(i.Visibility));
        (await host.Authoring.PostJson($"entries/{notes}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);

        using var publisher = await PublisherAsync(host);
        var page = System.Text.Json.JsonSerializer.SerializeToNode(changes, Json.AroniaJson.Context.SyncChanges)!;
        (await publisher.PostJson("sync/push", new JsonObject { ["changes"] = page, ["theirs"] = true })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal("members", await EffectiveAsync(host, notes));
    }

    /// <summary>
    /// The required-reference rule was checked for the entry whose visibility changed, not for the pages under it that
    /// narrow with it: the site settings require the journal, and making the home page members-only made the journal
    /// members-only too, leaving a public required reference that some readers get as <c>null</c>.
    /// </summary>
    [Fact]
    public async Task A_page_narrowing_with_its_section_keeps_what_requires_it_readable()
    {
        await using var host = await SampleContent.StartAsync();
        var home = SampleContent.Id("home").ToString();
        var refused = (await host.Authoring.PostJson($"entries/{home}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenceRestricted");
        Assert.Contains(SampleContent.Id("settings").ToString(), (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal("public", await EffectiveAsync(host, SampleContent.Id("journal").ToString()));
    }

    /// <summary>
    /// A read token's groups could hold <c>|</c> or <c>&amp;</c> (a model that declares no groups takes free-form names),
    /// which a stored visibility uses to join names, and commas, which the visitor header splits on.
    /// </summary>
    [Fact]
    public void A_read_tokens_group_names_can_not_hold_the_visibility_syntax()
    {
        foreach (var name in new[] { "members|staff", "members&staff", "members,staff", "members staff" })
        {
            var errors = new CreateToken { Kind = "read", Name = "Front end", Site = "main", Groups = [name] }.Validate().ToList();
            Assert.Contains(errors, e => e.Pointer == "/groups");
        }
        Assert.Empty(new CreateToken { Kind = "read", Name = "Front end", Site = "main", Groups = ["members-plus"] }.Validate());
    }
}
