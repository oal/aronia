using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Shared components that hold shared components (docs/spec/03-content-model.md#components): how far a read expands them, and that publishing refuses
/// one that would hold itself. On a model where a hero holds heroes, in a list, inside an embedded component and in rich text.
/// </summary>
public sealed class SharedComponentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync()
    {
        EditedModel.Use(m =>
        {
            JsonObject Like(string type, string field, string key, params string[] components)
            {
                var copy = EditedModel.Field(m, type, field).DeepClone().AsObject();
                (copy["key"], copy["localized"], copy["components"]) = (key, false, new JsonArray([.. components.Select(c => (JsonNode)c)]));
                copy.Remove("interface");
                return copy;
            }
            var (items, story, inside) = (Like("article", "sections", "items", "faq", "hero"), Like("article", "body", "story", "hero"), Like("article", "sections", "inside", "hero"));
            SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(items);
            SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(story);
            SchemaPlanTests.Type(m, "faq")["fields"]!.AsArray().Add(inside);
        });
        return EditedModel.StartAsync();
    }

    private static JsonNode Shared(string id) => new JsonObject { ["type"] = "hero", ["ref"] = id };

    private static JsonObject Holding(params IEnumerable<string> ids) => new() { ["items"] = new JsonArray([.. ids.Select(Shared)]) };

    private static async Task<string> HeroAsync(AroniaTestHost host, string headline, params IEnumerable<string> held)
    {
        var fields = Holding(held);
        fields["headline"] = headline;
        return await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = fields });
    }

    /// <summary>A published article at /en that holds a hero.</summary>
    private static async Task<string> PageAsync(AroniaTestHost host, string hero)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        return await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["sections"] = new JsonArray(Shared(hero)) }));
    }

    private static async Task<string> ChangesetAsync(AroniaTestHost host, string hero, JsonObject set)
    {
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, hero, changeset, set)).Expect(HttpStatusCode.OK);
        return changeset;
    }

    /// <summary>Publishes what the rule refuses, as content published before it was: the model says for a moment that no hero can hold itself.</summary>
    private static async Task PublishAsBeforeAsync(AroniaTestHost host, string hero)
    {
        var type = host.Services.GetRequiredService<SchemaRegistry>().Schema.FindType("hero")!;
        type.MayHoldItself = false;
        try
        {
            (await host.Authoring.PostJson($"entries/{hero}/publish")).Expect(HttpStatusCode.OK);
        }
        finally
        {
            type.MayHoldItself = true;
        }
    }

    private static JsonObject Refused(Reply reply, string entry, string through)
    {
        var problem = reply.Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains($"'{entry}' would hold itself", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains(through, (string?)problem["detail"], StringComparison.Ordinal);
        return problem;
    }

    private static int Expanded(JsonNode? answer) => Regex.Count(answer!.ToJsonString(), "\"sys\":\\{\"ref\":\"");

    /// <summary>How many shared components are expanded one inside the other, from a list that holds one.</summary>
    private static int Depth(JsonNode? list)
    {
        var depth = 0;
        for (var item = First(list); item?["sys"] is not null; item = First(item["fields"]!["items"]))
        {
            Assert.NotNull(item["fields"]!["headline"]);
            depth++;
        }
        return depth;

        static JsonNode? First(JsonNode? list) => list!.AsArray().FirstOrDefault();
    }

    [Fact]
    public async Task A_direct_publish_and_a_dry_run_refuse_a_shared_component_that_would_hold_itself()
    {
        await using var host = await StartAsync();
        var a = await HeroAsync(host, "A");
        var b = await HeroAsync(host, "B", a);
        var c = await HeroAsync(host, "C", b);

        (await Cs.PatchAsync(host, a, null, Holding(a))).Expect(HttpStatusCode.OK);
        var problem = Refused(await host.Authoring.PostJson($"entries/{a}/publish"), a, "the shared component itself");
        Assert.Equal("/fields/items/0", (string?)problem["errors"]![0]!["pointer"]);

        // Through others, from an embedded component and from rich text.
        (await Cs.PatchAsync(host, a, null, Holding(c))).Expect(HttpStatusCode.OK);
        Refused(await host.Authoring.PostJson($"entries/{a}/publish?dryRun=true"), a, c);
        Refused(await host.Authoring.PostJson($"entries/{a}/publish"), a, c);
        (await Cs.PatchAsync(host, a, null, new JsonObject { ["items"] = new JsonArray(new JsonObject { ["type"] = "faq", ["fields"] = new JsonObject { ["inside"] = new JsonArray(Shared(b)) } }) })).Expect(HttpStatusCode.OK);
        Refused(await host.Authoring.PostJson($"entries/{a}/publish"), a, b);
        (await Cs.PatchAsync(host, a, null, new JsonObject
        {
            ["items"] = new JsonArray(),
            ["story"] = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray(new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["componentType"] = "hero", ["ref"] = c } }) },
        })).Expect(HttpStatusCode.OK);
        Refused(await host.Authoring.PostJson($"entries/{a}/publish"), a, c);

        // The same component many times and by two ways is no circle.
        (await Cs.PatchAsync(host, a, null, new JsonObject { ["story"] = new JsonObject { ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 }, ["content"] = new JsonArray() } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        await HeroAsync(host, "D", a, a, b, c);
    }

    [Fact]
    public async Task A_changeset_and_a_plan_are_refused_and_validate_names_each_component_in_the_circle()
    {
        await using var host = await StartAsync();
        var (a, b, outside) = (await HeroAsync(host, "A"), await HeroAsync(host, "B"), await HeroAsync(host, "Outside"));
        var changeset = await ChangesetAsync(host, a, Holding(b));
        (await Cs.PatchAsync(host, b, changeset, Holding(a))).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, outside, changeset, Holding(a))).Expect(HttpStatusCode.OK);
        var problems = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json["problems"]!.AsArray();
        Assert.Equal(new[] { a, b }.Order(), problems.Select(p => (string?)p!["entry"]).Order());
        Assert.All(problems, p => Assert.Equal("fieldInvalid", (string?)p!["problem"]!["reason"]));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        var plan = JsonNode.Parse($$"""
            { "version": 1, "namespace": "0198c0de-0000-7000-8000-0000000000aa", "changeset": { "title": "Circle" }, "publish": true, "steps": [
              { "set": "{{a}}", "fields": { "items": [ { "type": "hero", "ref": "{{b}}" } ] } }, { "set": "{{b}}", "fields": { "items": [ { "type": "hero", "ref": "{{a}}" } ] } } ] }
            """)!;
        (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Fact]
    public async Task Two_changesets_that_are_each_fine_alone_do_not_both_publish()
    {
        await using var host = await StartAsync();
        var (a, b) = (await HeroAsync(host, "A"), await HeroAsync(host, "B"));
        var first = await ChangesetAsync(host, a, Holding(b));
        var second = await ChangesetAsync(host, b, Holding(a));
        foreach (var changeset in new[] { first, second })
        {
            Assert.Empty((await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json["problems"]!.AsArray());
        }
        var replies = await Task.WhenAll(host.Authoring.PostJson($"changesets/{first}/publish"), host.Authoring.PostJson($"changesets/{second}/publish"));
        Assert.Single(replies, r => r.Status == HttpStatusCode.OK);
        replies.Single(r => r.Status != HttpStatusCode.OK).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Fact]
    public async Task Scheduled_changesets_are_checked_over_each_other_and_a_publish_that_would_close_a_circle_with_one_is_refused()
    {
        await using var host = await StartAsync();
        var (a, b) = (await HeroAsync(host, "A"), await HeroAsync(host, "B"));
        var first = await ChangesetAsync(host, a, Holding(b));
        var second = await ChangesetAsync(host, b, Holding(a));
        Task<Reply> ScheduleAsync(string changeset, int hours) =>
            host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(hours).ToString("O") });
        (await ScheduleAsync(first, 2)).Expect(HttpStatusCode.OK);
        Refused(await ScheduleAsync(second, 3), b, a);

        // Now, or due before it: the one scheduled first would fail then.
        Assert.Equal("fieldInvalid", (string?)(await host.Authoring.PostJson($"changesets/{second}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled")["cause"]!["reason"]);
        (await ScheduleAsync(second, 1)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
    }

    [Fact]
    public async Task A_restored_component_is_checked_when_it_is_published_again()
    {
        await using var host = await StartAsync();
        var b = await HeroAsync(host, "B");
        var a = await HeroAsync(host, "A", b);
        (await host.Authoring.PostConfirmed($"entries/{a}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{a}/restore")).Expect(HttpStatusCode.OK);
        // What was published before the delete doesn't count until it is published again; then both do.
        var changeset = await ChangesetAsync(host, b, Holding(a));
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = a, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await host.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, b, null, Holding(a))).Expect(HttpStatusCode.OK);
        Refused(await host.Authoring.PostJson($"entries/{b}/publish"), b, a);
    }

    /// <summary>Random changes of what a few shared components hold: a publish is refused when, and only when, a component it changes would hold itself.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_publish_is_refused_exactly_when_it_would_make_a_circle(int seed)
    {
        await using var host = await StartAsync();
        var random = new Random(seed);
        var heroes = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            heroes.Add(await HeroAsync(host, $"Hero {i}"));
        }
        var published = heroes.ToDictionary(h => h, _ => new HashSet<string>());
        var (refused, passed) = (0, 0);
        for (var step = 0; step < 30; step++)
        {
            var changeset = await Cs.CreateAsync(host);
            var next = published.ToDictionary(p => p.Key, p => p.Value);
            var changed = heroes.OrderBy(_ => random.Next()).Take(1 + random.Next(3)).ToList();
            foreach (var hero in changed)
            {
                next[hero] = [.. heroes.Where(_ => random.Next(5) == 0)];
                var set = Holding(next[hero]);
                set["headline"] = $"Step {step}";
                (await Cs.PatchAsync(host, hero, changeset, set, "en")).Expect(HttpStatusCode.OK);
            }
            var circles = changed.Where(h => Reaches(next, h)).Order().ToList();
            var problems = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json["problems"]!.AsArray();
            Assert.Equal(circles, problems.Select(p => (string)p!["entry"]!).Order());
            var reply = await host.Authoring.PostJson($"changesets/{changeset}/publish");
            if (circles.Count > 0)
            {
                reply.Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
                refused++;
            }
            else
            {
                reply.Expect(HttpStatusCode.OK);
                published = next;
                passed++;
            }
        }
        Assert.True(refused > 3 && passed > 3, $"{refused} refused, {passed} published");

        static bool Reaches(Dictionary<string, HashSet<string>> holds, string start)
        {
            var seen = new HashSet<string>();
            var open = new Stack<string>(holds[start]);
            while (open.TryPop(out var id))
            {
                if (id == start)
                {
                    return true;
                }
                if (seen.Add(id))
                {
                    holds[id].ToList().ForEach(open.Push);
                }
            }
            return false;
        }
    }

    /// <summary>What a publish reads for the check: a statement for each level of what its components hold, however many it changes, and none without such a component.</summary>
    [Fact]
    public async Task The_check_reads_a_level_at_a_time_however_many_components_are_published()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Npgsql's statements; the check asks both storages the same.");
        await using var host = await StartAsync();
        var leaf = await HeroAsync(host, "Leaf");
        var middle = await HeroAsync(host, "Middle", leaf);
        var tops = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            tops.Add(Guid.Parse(await HeroAsync(host, $"Top {i}", await HeroAsync(host, $"Between {i}", middle))));
        }
        var author = Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author("Kari")));
        var input = new PublishChangeset { Changeset = Guid.NewGuid() };
        await host.Services.GetRequiredService<OperationExecutor>().RunInTransactionAsync(
            host.Services.GetRequiredService<OperationCatalog>().Get(input.GetType()), host.Actor, input, async (ctx, _) =>
            {
                async Task<long> StatementsAsync(params Guid[] ids)
                {
                    var inputs = await ctx.Content.GetEntryInputsAsync(ids, Ct);
                    var outcomes = Publisher.Prepare(ctx, [.. ids.Select(id => EntryLoader.Load(ctx, inputs[id], null)).Select(e => new EntryPlan(e) { Publish = [e.Variant("en") ?? e.Invariant] })], null);
                    var state = new FutureState(ctx);
                    outcomes.ForEach(o => state.Apply(o.After));
                    // With a statement of its own, as counting none would say that nothing was counted.
                    return await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
                    {
                        await ctx.Content.GetEntryAsync(author, Ct);
                        Assert.Empty(await Publishing.FindHoldingThemselvesAsync(state, outcomes, Ct));
                    }) - 1;
                }

                Assert.Equal(0, await StatementsAsync(author));
                Assert.Equal(0, await StatementsAsync(Guid.Parse(leaf)));
                // The ones between, the middle one and the leaf.
                Assert.Equal(3, await StatementsAsync(tops[0]));
                Assert.Equal(3, await StatementsAsync([.. tops]));
            }, Ct);
    }

    [Fact]
    public async Task Every_read_of_a_component_that_holds_itself_is_expanded_five_levels_deep()
    {
        await using var host = await StartAsync();
        var a = await HeroAsync(host, "A");
        var b = await HeroAsync(host, "B", a);
        var page = await PageAsync(host, b);
        (await Cs.PatchAsync(host, a, null, Holding(b))).Expect(HttpStatusCode.OK);

        // Drafted: a preview shows what publishing refuses.
        var token = (string)(await host.Authoring.PostJson("preview-tokens", new JsonObject { ["site"] = "docs", ["shared"] = true })).Expect(HttpStatusCode.Created).Json["secret"]!;
        Assert.Equal(5, Depth((await host.Query.GetJson($"entries/{page}?site=docs&locale=en", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["fields"]!["sections"]));
        Assert.Equal(2, Depth((await host.Query.GetJson($"entries/{page}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!["sections"]));

        // Published before it was refused.
        await PublishAsBeforeAsync(host, a);
        Assert.Equal(5, Depth((await host.Query.GetJson($"entries/{page}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!["sections"]));
        Assert.Equal(5, Depth((await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["sections"]));
        Assert.Equal(5, Depth((await host.Query.GetJson("entries?site=docs&type=article&locale=en")).Expect(HttpStatusCode.OK).Json["items"]![0]!["fields"]!["sections"]));
        Assert.Equal(5, Depth((await host.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!["items"]));
        Assert.Equal(5, Depth((await Cs.EntryAsync(host, page, locale: "en"))["fields"]!["sections"]));
        Assert.Equal(5, Depth((await Cs.EntryAsync(host, a, locale: "en"))["fields"]!["items"]));

        // GraphQL selects a depth itself; past the fifth a component has no fields.
        var selection = "headline";
        for (var i = 0; i < 6; i++)
        {
            selection = $"headline items {{ ... on Hero {{ {selection} }} }}";
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql")
        {
            Content = new StringContent(new JsonObject { ["query"] = $"{{ articles(site: \"docs\", locale: \"en\") {{ nodes {{ sections {{ ... on Hero {{ {selection} }} }} }} }} }}" }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var answer = JsonNode.Parse(await (await host.Query.SendAsync(request, Ct)).Content.ReadAsStringAsync(Ct))!;
        Assert.Null(answer["errors"]);
        Assert.Equal(5, Regex.Count(answer.ToJsonString(), "\"headline\":\"[AB]\""));

        // A webhook's document.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "pages", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Again" }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        JsonNode? delivery = null;
        await host.WaitForEventsAsync(Ct);
        for (var deadline = DateTime.UtcNow.AddSeconds(30); delivery is null && DateTime.UtcNow < deadline; await Task.Delay(50, Ct))
        {
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            delivery = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().FirstOrDefault();
        }
        Assert.Equal(5, Depth(delivery!["payload"]!["data"]!["document"]!["body"]!["fields"]!["sections"]));

        // Publishing one of the two without what makes the circle puts it right.
        (await Cs.PatchAsync(host, a, null, Holding())).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(2, Depth((await host.Query.GetJson($"entries/{page}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!["sections"]));
    }

    [Fact]
    public async Task An_entry_is_read_with_at_most_a_thousand_shared_components()
    {
        await using var host = await StartAsync();
        // 1 + 12 + 144 + 1 728.
        var hero = await HeroAsync(host, "0");
        for (var i = 1; i < 4; i++)
        {
            hero = await HeroAsync(host, $"{i}", Enumerable.Repeat(hero, 12));
        }
        var page = await PageAsync(host, hero);
        Assert.Equal(1000, Expanded((await host.Query.GetJson($"entries/{page}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json));
        var listed = (await host.Query.GetJson("entries?site=docs&type=article&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(1000, Expanded(listed));
        var read = await Cs.EntryAsync(host, page, locale: "en");
        Assert.Equal(1000, Expanded(read));

        // What was read is taken back as it was, those left as stored too.
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["sections"] = read["fields"]!["sections"]!.DeepClone() }, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal("published", (string?)(await Cs.EntryAsync(host, page, locale: "en"))["sys"]!["status"]);
    }

    [Fact]
    public async Task An_entry_is_read_with_shared_components_up_to_a_size_and_one_left_as_stored_can_be_embedded()
    {
        await using var host = await StartAsync();
        // Its document has the headline as its title too: a million characters.
        var hero = await HeroAsync(host, new string('h', 500_000));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["sections"] = new JsonArray([.. Enumerable.Repeat(hero, 12).Select(Shared)]) }));
        var read = (await host.Query.GetJson($"entries/{page}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(4, Expanded(read));
        var sections = read["fields"]!["sections"]!.AsArray();
        Assert.All(sections.Skip(4), s => Assert.Equal(["key", "ref", "type"], s!.AsObject().Select(p => p.Key).Order()));
        Assert.Equal(4, Expanded((await host.Query.GetJson("entries?site=docs&type=article&locale=en")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(4, Expanded(await Cs.EntryAsync(host, page, locale: "en")));

        // The last one, which the read left as stored, is embedded with its fields; what is embedded isn't shared.
        var key = (string)sections[11]!["key"]!;
        (await host.Authoring.PostJson($"entries/{page}/components/{key}/inline?locale=en")).Expect(HttpStatusCode.OK);
        var embedded = (await Cs.EntryAsync(host, page, locale: "en"))["fields"]!["sections"]![11]!;
        Assert.Equal("""{"ref":null}""", embedded["sys"]!.ToJsonString());
        Assert.Equal(500_000, ((string)embedded["fields"]!["headline"]!).Length);
        (await host.Authoring.PostJson($"entries/{page}/components/{key}/inline?locale=en")).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
    }

    private static async Task<JsonObject> GraphQLAsync(AroniaTestHost host, string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "graphql") { Content = new StringContent(new JsonObject { ["query"] = query }.ToJsonString(), Encoding.UTF8, "application/json") };
        return JsonNode.Parse(await (await host.Query.SendAsync(request, Ct)).Content.ReadAsStringAsync(Ct))!.AsObject();
    }

    /// <summary>What expanding brings into an answer has one limit: a listing, a batch and a GraphQL operation past it are refused whole.</summary>
    [Fact]
    public async Task An_answer_that_would_expand_too_much_is_refused_whole_and_a_smaller_one_is_complete()
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:MaxExpandedSize"] = "35000" });
        // An article brings in a bit over 10 000 (the headline, and the document's title): three fit, four don't.
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = new string('h', 5000) } });
        var (author, root) = await Entries.DocsRootAsync(host);
        async Task<string> ArticleAsync(string slug, int heroes) =>
            await Entries.CreateAndPublishAsync(host, Entries.Article(slug, slug, author, parent: root, extra: new JsonObject { ["sections"] = new JsonArray([.. Enumerable.Repeat(hero, heroes).Select(Shared)]) }));
        var pages = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            pages.Add(await ArticleAsync($"page-{i}", 1));
        }
        var listed = $"entries?site=docs&type=article&locale=en&where[parent]={root}";
        Assert.Equal(3, Expanded((await host.Query.GetJson($"{listed}&limit=3")).Expect(HttpStatusCode.OK).Json));
        var refused = await host.Query.GetJson($"{listed}&limit=4");
        Assert.Contains("Aronia:Query:MaxExpandedSize", (string?)refused.Problem(HttpStatusCode.BadRequest, "usage", "tooComplex")["detail"], StringComparison.Ordinal);
        Assert.Contains("no-store", refused.Header("Cache-Control"), StringComparison.Ordinal);
        // Without the components there is nothing to refuse.
        (await host.Query.GetJson($"{listed}&limit=4&select=heading")).Expect(HttpStatusCode.OK);

        JsonObject Batch(int count) => new([.. pages.Take(count).Select((p, i) => KeyValuePair.Create($"p{i}", (JsonNode?)new JsonObject { ["entry"] = new JsonObject { ["site"] = "docs", ["id"] = p, ["locale"] = "en" } }))]);
        Assert.Equal(3, Expanded((await host.Query.PostJson("batch", Batch(3))).Expect(HttpStatusCode.OK).Json));
        (await host.Query.PostJson("batch", Batch(4))).Problem(HttpStatusCode.BadRequest, "usage", "tooComplex");

        string Operation(int count) => $"{{ {string.Join(' ', pages.Take(count).Select((p, i) => $"p{i}: entry(site: \"docs\", locale: \"en\", id: \"{p}\") {{ ... on Article {{ sections {{ ... on Hero {{ headline }} }} }} }}"))} }}";
        var three = await GraphQLAsync(host, Operation(3));
        Assert.Null(three["errors"]);
        Assert.Equal(3, three["data"]!.AsObject().Count(f => f.Value is not null));
        var four = await GraphQLAsync(host, Operation(4));
        Assert.Equal("tooComplex", (string?)four["errors"]![0]!["extensions"]!["reason"]);
        Assert.Null(four["data"]);

        // The entries a selection expands count, at each level: the page links to one that expands its own.
        var links = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Links", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = pages[0] } } });
        var linking = await Entries.CreateAndPublishAsync(host, Entries.Article("linking", "Linking", author, parent: root, extra: new JsonObject { ["sections"] = new JsonArray([.. Enumerable.Repeat(links, 5).Select(Shared)]) }));
        (await host.Query.GetJson($"entries/{linking}?site=docs&locale=en&select=sections{{...hero{{callToAction{{heading}}}}}}")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"entries/{linking}?site=docs&locale=en&select=sections{{...hero{{callToAction{{sections}}}}}}")).Problem(HttpStatusCode.BadRequest, "usage", "tooComplex");

        // The site's own reads have the limit each, not a page's together.
        var reader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "docs", Locale = "en" }, cancellationToken: Ct);
        foreach (var page in pages)
        {
            Assert.NotNull(await reader.EntryAsync<TestModel.Article>(Guid.Parse(page), cancellationToken: Ct));
        }

        // The authoring API reads an entry, too large for an answer or not, so it can be changed.
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = "pages", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        var large = await ArticleAsync("large", 5);
        (await host.Query.GetJson($"entries/{large}?site=docs&locale=en")).Problem(HttpStatusCode.BadRequest, "usage", "tooComplex");
        Assert.Equal(5, Expanded(await Cs.EntryAsync(host, large, locale: "en")));

        // Webhooks: each document that fits by itself is delivered, however many come at once; the one that doesn't goes out as ids.
        foreach (var page in pages)
        {
            (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = $"Again {page}" }, "en")).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        }
        await host.WaitForEventsAsync(Ct);
        List<JsonNode> deliveries = [];
        for (var deadline = DateTime.UtcNow.AddSeconds(30); deliveries.Count < 5 && DateTime.UtcNow < deadline; await Task.Delay(50, Ct))
        {
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            deliveries = [.. (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(d => d!["payload"]!["data"]!)];
        }
        Assert.Equal(pages.Append(large).Order(), deliveries.Select(d => (string)d["entryId"]!).Order());
        Assert.All(deliveries, d =>
        {
            var tooLarge = (string?)d["entryId"] == large;
            Assert.Equal(tooLarge ? "documentTooLarge" : null, (string?)d["documentReason"]);
            Assert.Equal(tooLarge ? 0 : 1, d["document"] is { } document ? Expanded(document) : 0);
        });
    }

    /// <summary>#466: the text's link needs a stub of the page, the shared component's link the whole of it, in a later round.</summary>
    [Fact]
    public async Task A_page_linked_to_in_the_text_is_expanded_in_a_shared_component_that_links_to_it_too()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var target = await Entries.CreateAndPublishAsync(host, Entries.Article("target", "Target", author, parent: root));
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "hero", ["locale"] = "en",
            ["fields"] = new JsonObject { ["headline"] = "Shared", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = target } },
        });
        var body = JsonNode.Parse($$"""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
              { "type": "text", "text": "There", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] } ] }
            """);
        var page = await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Page", author, parent: root, extra: new JsonObject { ["body"] = body, ["sections"] = new JsonArray(Shared(hero)) }));
        var fields = (await host.Query.GetJson($"entries/{page}?site=docs&locale=en&select=body,sections{{...hero{{callToAction{{heading}}}}}}")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("Target", (string?)fields["sections"]![0]!["fields"]!["callToAction"]!["ref"]!["fields"]!["heading"]);
        Assert.Equal("/en/target", (string?)fields["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["url"]);
    }
}
