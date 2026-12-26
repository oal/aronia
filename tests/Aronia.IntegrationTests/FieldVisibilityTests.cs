using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Reading;
using Aronia.Query;
using Aronia.GraphQL;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// Field visibility (M20-B, docs/spec/09-security.md#visibility-m20): a public article's members-only field never
/// reaches a reader its visibility doesn't admit (REST, batch, GraphQL, expanded references, search, a
/// <c>visibility: public</c> webhook), and does reach a member; a field for authoring only reaches no Query API reader.
/// </summary>
public sealed class FieldVisibilityTests
{
    private const string Secret = "zebramembernote";
    private const string Editorial = "zebraeditornote";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Action<HttpRequestMessage> As(string token, string? visitor = null) => r =>
    {
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (visitor is not null)
        {
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", visitor);
        }
    };

    private static async Task<string> ReadTokenAsync(AroniaTestHost host, params string[] groups) =>
        (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "docs", ["groups"] = new JsonArray([.. groups.Select(g => (JsonNode)g)]),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;

    /// <summary>A published root article and a published child with both notes; the root's <c>related</c> is the child.</summary>
    private static async Task<(string Root, string Child)> SeedAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("noted", "Noted", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "An open summary", ["memberNote"] = $"Members {Secret}", ["editorNote"] = $"Editors {Editorial}",
        }));
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["related"] = child } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        return (root, child);
    }

    private static string GraphQL(string root) => $$"""
        {
          articles(site: "docs", first: 10) { nodes { id memberNote editorNote memberNoteLine editorNoteLine } }
          entry(id: "{{root}}", site: "docs") { ... on Article { related { ... on Article { memberNote editorNote memberNoteLine editorNoteLine } } } }
        }
        """;

    /// <summary>The reads that could carry a field's value: one entry, a listing, a selection naming it, an expanded reference, a path, batch, GraphQL.</summary>
    private static async Task<List<string>> ReadAllAsync(AroniaTestHost host, string root, string child, Action<HttpRequestMessage>? auth)
    {
        var bodies = new List<string>();
        foreach (var url in new[]
        {
            $"entries/{child}?site=docs",
            $"entries/{child}?site=docs&select=heading,memberNote,editorNote,memberNoteLine,editorNoteLine",
            $"entries/{child}?site=docs&select=memberNoteLine,editorNoteLine",
            "entries?site=docs&type=article",
            $"entries/{root}?site=docs&select=heading,related{{*}}",
            "sites/docs/resolve?path=/en/noted",
            "sites/docs/tree?depth=2&select=*",
        })
        {
            bodies.Add((await host.Query.GetJson(url, auth)).Expect(HttpStatusCode.OK).Json.ToJsonString());
        }
        bodies.Add((await host.Query.PostJson("batch", new JsonObject
        {
            ["one"] = new JsonObject { ["entry"] = new JsonObject { ["site"] = "docs", ["id"] = child } },
            ["list"] = new JsonObject { ["entries"] = new JsonObject { ["site"] = "docs", ["type"] = "article", ["select"] = "*,related{*}" } },
        }, auth)).Expect(HttpStatusCode.OK).Json.ToJsonString());
        bodies.Add((await host.Query.PostJson("graphql", new JsonObject { ["query"] = GraphQL(root) }, auth)).Expect(HttpStatusCode.OK).Json.ToJsonString());
        return bodies;
    }

    [Fact]
    public async Task A_members_only_field_reaches_members_only_and_a_field_for_authoring_reaches_no_reader()
    {
        await using var host = await Hosts.StartAsync();
        var (root, child) = await SeedAsync(host);

        // Anonymous: neither note, on any read; the field is left out, not null.
        foreach (var body in await ReadAllAsync(host, root, child, null))
        {
            Assert.DoesNotContain(Secret, body, StringComparison.Ordinal);
            Assert.DoesNotContain(Editorial, body, StringComparison.Ordinal);
        }
        var anonymous = (await host.Query.GetJson($"entries/{child}?site=docs")).Expect(HttpStatusCode.OK);
        Assert.False(anonymous.Json["fields"]!.AsObject().ContainsKey("memberNote"));
        Assert.False(anonymous.Json["fields"]!.AsObject().ContainsKey("editorNote"));
        // Computed values have rules of their own.
        Assert.False(anonymous.Json["fields"]!.AsObject().ContainsKey("memberNoteLine"));
        Assert.False(anonymous.Json["fields"]!.AsObject().ContainsKey("editorNoteLine"));
        Assert.Equal("An open summary", (string?)anonymous.Json["fields"]!["summary"]);
        Assert.True(anonymous.Response.Headers.CacheControl!.Public);
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = GraphQL(root) })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(graphql["errors"]);
        Assert.All(graphql["data"]!["articles"]!["nodes"]!.AsArray(), n => Assert.Null(n!["memberNote"]));

        // A member gets the members' note (the answer is private), still not the editors'; one signed in to no group doesn't.
        var token = await ReadTokenAsync(host, "members");
        var memberBodies = await ReadAllAsync(host, root, child, As(token, "members"));
        Assert.All(memberBodies, b => Assert.DoesNotContain(Editorial, b, StringComparison.Ordinal));
        Assert.All(memberBodies, b => Assert.Contains(Secret, b, StringComparison.Ordinal));
        var member = (await host.Query.GetJson($"entries/{child}?site=docs", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.Equal($"Members {Secret}", (string?)member.Json["fields"]!["memberNote"]);
        Assert.Equal($"Note: Members {Secret}", (string?)member.Json["fields"]!["memberNoteLine"]);
        // Selecting nothing but the computed value makes the answer theirs alone too.
        var line = (await host.Query.GetJson($"entries/{child}?site=docs&select=memberNoteLine", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.Equal([$"Note: Members {Secret}"], line.Json["fields"]!.AsObject().Select(f => (string?)f.Value));
        Assert.True(line.Response.Headers.CacheControl!.Private);
        Assert.True(member.Response.Headers.CacheControl!.Private);
        Assert.Contains("Aronia-Visitor-Groups", member.Header("Vary")!, StringComparison.Ordinal);
        foreach (var body in await ReadAllAsync(host, root, child, As(token, "signedIn")))
        {
            Assert.DoesNotContain(Secret, body, StringComparison.Ordinal);
        }

        // A preview reads what members read (and drafts), never the editors' note; the Authoring API has both.
        var preview = await PreviewTests.PreviewTokenAsync(host, "docs", shared: true);
        var previewed = (await host.Query.GetJson($"entries/{child}?site=docs", PreviewTests.With(preview))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal($"Members {Secret}", (string?)previewed["fields"]!["memberNote"]);
        Assert.False(previewed["fields"]!.AsObject().ContainsKey("editorNote"));
        Assert.Equal($"Note: Members {Secret}", (string?)previewed["fields"]!["memberNoteLine"]);
        Assert.False(previewed["fields"]!.AsObject().ContainsKey("editorNoteLine"));
        var authoring = (await host.Authoring.GetJson($"entries/{child}")).Expect(HttpStatusCode.OK).Json.ToJsonString();
        Assert.Contains(Secret, authoring, StringComparison.Ordinal);
        Assert.Contains(Editorial, authoring, StringComparison.Ordinal);

        // Search never indexed either note, for anyone; the summary is found.
        foreach (var auth in new[] { null, As(token, "members") })
        {
            Assert.Empty((await host.Query.GetJson($"search?site=docs&q={Secret}", auth)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
            Assert.Empty((await host.Query.GetJson($"search?site=docs&q={Editorial}", auth)).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        }
        Assert.NotEmpty((await host.Query.GetJson("search?site=docs&q=open+summary")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE tsv::text LIKE '%zebramember%' OR tsv::text LIKE '%zebraeditor%'"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_search_documents WHERE tsv::text LIKE '%zebramember%' OR tsv::text LIKE '%zebraeditor%'"));
    }

    [Fact]
    public async Task Filtering_or_sorting_on_a_field_the_reader_isnt_admitted_to_is_refused_as_hidden()
    {
        await using var host = await Hosts.StartAsync();
        var (root, child) = await SeedAsync(host);
        var where = $"entries?site=docs&type=article&where[memberNote][eq]=Members%20{Secret}";
        var refused = (await host.Query.GetJson(where)).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        Assert.Equal("/where", (string?)refused["errors"]![0]!["pointer"]);
        (await host.Query.GetJson("entries?site=docs&type=article&sort=memberNote")).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        var graphql = (await host.Query.PostJson("graphql", new JsonObject { ["query"] = """{ articles(site: "docs", where: { memberNote: { eq: "x" } }) { nodes { id } } }""" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("fieldHidden", (string?)graphql["errors"]![0]!["extensions"]!["reason"]);

        // A member filters and sorts on it.
        var token = await ReadTokenAsync(host, "members");
        var found = (await host.Query.GetJson(where, As(token, "members"))).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([child], found["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList());
        (await host.Query.GetJson("entries?site=docs&type=article&sort=memberNote", As(token, "members"))).Expect(HttpStatusCode.OK);
        _ = root;
    }

    [Fact]
    public async Task Filtering_or_sorting_on_a_members_only_field_makes_the_answer_private_on_every_surface()
    {
        await using var host = await Hosts.StartAsync();
        var (_, child) = await SeedAsync(host);
        var token = await ReadTokenAsync(host, "members");
        var where = $"entries?site=docs&type=article&where[memberNote][eq]=Members%20{Secret}&select=heading";
        var refused = (await host.Query.GetJson(where)).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        Assert.Equal("/where", (string?)refused["errors"]![0]!["pointer"]);
        var refusedGql = (await host.Query.GetJson("graphql?query=" + Uri.EscapeDataString(
            $$"""{ articles(site: "docs", where: { memberNote: { eq: "Members {{Secret}}" } }) { nodes { id } } }"""))).Expect(HttpStatusCode.OK);
        Assert.Equal("fieldHidden", (string?)refusedGql.Body!["errors"]![0]!["extensions"]!["reason"]);

        // An admitted reader gets the results, and the answer is private even though it only selects public fields.
        var memberWhere = (await host.Query.GetJson(where, As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.Equal([child], memberWhere.Json["items"]!.AsArray().Select(i => (string)i!["id"]!).ToList());
        Assert.True(memberWhere.Response.Headers.CacheControl!.Private);
        var memberSort = (await host.Query.GetJson("entries?site=docs&type=article&sort=memberNote&select=heading", As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.True(memberSort.Response.Headers.CacheControl!.Private);

        var gqlQuery = $$"""{ articles(site: "docs", where: { memberNote: { eq: "Members {{Secret}}" } }, sort: [memberNote_ASC]) { nodes { id heading } } }""";
        var memberGql = (await host.Query.GetJson("graphql?query=" + Uri.EscapeDataString(gqlQuery), As(token, "members"))).Expect(HttpStatusCode.OK);
        Assert.Null(memberGql.Body!["errors"]);
        Assert.True(memberGql.Response.Headers.CacheControl!.Private);
        Assert.Equal(memberWhere.Json["items"]!.AsArray().Select(i => (string?)i!["id"]),
            memberGql.Body["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["id"]));

        // In process, a non-personal scope that admits the field is still marked restricted for each use.
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var scope = new ReadScope(ReadSource.Published, engine.Schema.FindSite("docs")!, Reader.WithGroups(["members"])) { Personal = false };
        var hiddenWhere = new JsonObject { ["memberNote"] = new JsonObject { ["eq"] = $"Members {Secret}" } };
        var entries = await engine.EntriesAsync(scope, new EntriesRequest { Type = "article", Select = "heading", Where = hiddenWhere }, Ct);
        Assert.True(entries.Restricted);
        var sorted = await engine.EntriesAsync(scope, new EntriesRequest { Type = "article", Select = "heading", Sort = "memberNote" }, Ct);
        Assert.True(sorted.Restricted);
        var counts = await engine.CountsAsync(scope, new CountsRequest
        {
            Type = "article", By = "author", Where = new JsonObject { ["memberNote"] = new JsonObject { ["exists"] = true } },
        }, Ct);
        Assert.True(counts.Restricted);
        var executor = new GraphQLExecutor(engine, host.Clock, new GraphQLOptions { Introspection = true });
        var gql = await executor.ExecuteAsync(new GraphQLRequest(
            $$"""{ articles(site: "docs", where: { memberNote: { eq: "Members {{Secret}}" } }, sort: [memberNote_ASC]) { nodes { id } } }"""),
            _ => ValueTask.FromResult(scope), Ct);
        Assert.True(gql.Restricted);
        Assert.Null(gql.Body["errors"]);
        var reader = host.Services.GetRequiredService<SiteReaders>().Open(scope, "en", cancellationToken: Ct);
        var typed = await reader.Query<Aronia.TestModel.Article>().Where(a => a.MemberNote, $"Members {Secret}").OrderBy(a => a.MemberNote).ToListAsync(Ct);
        Assert.Equal([child], typed.Select(t => t.Id.ToString()));
        Assert.True(reader.Personal);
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

    [Fact]
    public async Task A_public_webhook_carries_what_the_public_reads_and_every_entry_event_says_its_visibility()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: HookRole);
        var (author, root) = await Entries.DocsRootAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));

        // Saved only when it makes sense: public or nothing, with include, and a where the public could use.
        JsonObject Hook(string name) => new()
        {
            ["name"] = name, ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.published"), ["types"] = new JsonArray("article"), ["include"] = "document",
        };
        var bad = Hook("bad");
        bad["visibility"] = "members";
        (await host.Authoring.PostJson("webhooks", bad)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        bad["visibility"] = "public";
        bad.Remove("include");
        (await host.Authoring.PostJson("webhooks", bad)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var hidden = Hook("hidden");
        hidden["visibility"] = "public";
        hidden["where"] = new JsonObject { ["memberNote"] = new JsonObject { ["eq"] = "x" } };
        (await host.Authoring.PostJson("webhooks", hidden)).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");

        var publicHook = Hook("public index");
        publicHook["visibility"] = "public";
        var open = (string)(await host.Authoring.PostJson("webhooks", publicHook)).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        Assert.Equal("public", (string?)(await host.Authoring.GetJson($"webhooks/{open}")).Expect(HttpStatusCode.OK).Json["visibility"]);
        var everything = (string)(await host.Authoring.PostJson("webhooks", Hook("everything"))).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;

        var noted = await Entries.CreateAndPublishAsync(host, Entries.Article("noted", "Noted", author, parent: root, extra: new JsonObject
        {
            ["memberNote"] = $"Members {Secret}", ["editorNote"] = $"Editors {Editorial}",
        }));
        var body = Entries.Article("inside", "Inside", author, parent: root);
        body["visibility"] = new JsonArray("members");
        var inside = await Entries.CreateAndPublishAsync(host, body);

        var publicItems = await DeliveriesAsync(host, open, items => items.Count >= 2);
        var openOne = Data(publicItems.Single(d => (string?)Data(d)["entryId"] == noted));
        Assert.Equal("[]", openOne["visibility"]!.ToJsonString());
        var fields = openOne["document"]!["body"]!["fields"]!.AsObject();
        Assert.Equal("Noted", (string?)fields["heading"]);
        Assert.False(fields.ContainsKey("memberNote"));
        Assert.False(fields.ContainsKey("editorNote"));
        Assert.False(fields.ContainsKey("memberNoteLine"));
        Assert.False(fields.ContainsKey("editorNoteLine"));
        var withheld = Data(publicItems.Single(d => (string?)Data(d)["entryId"] == inside));
        Assert.Null(withheld["document"]);
        Assert.Equal(WebhookDocuments.Withheld, (string?)withheld["documentReason"]);
        Assert.Equal("[[\"members\"]]", withheld["visibility"]!.ToJsonString());

        // A webhook without it reads as authoring does: everything, both notes included.
        var allItems = await DeliveriesAsync(host, everything, items => items.Count >= 2);
        var full = Data(allItems.Single(d => (string?)Data(d)["entryId"] == noted))["document"]!["body"]!["fields"]!;
        Assert.Equal($"Members {Secret}", (string?)full["memberNote"]);
        Assert.Equal($"Editors {Editorial}", (string?)full["editorNote"]);
        Assert.NotNull(Data(allItems.Single(d => (string?)Data(d)["entryId"] == inside))["document"]);

        // Visibility can be taken off again; a webhook without include can't take it.
        (await host.Authoring.PatchJson($"webhooks/{open}", new JsonObject { ["visibility"] = "" })).Expect(HttpStatusCode.OK);
        Assert.Null((await host.Authoring.GetJson($"webhooks/{open}")).Expect(HttpStatusCode.OK).Json["visibility"]);
    }

    [Fact]
    public async Task A_field_gaining_or_losing_a_visibility_is_an_alter_step_that_drops_the_types_search_documents()
    {
        await using var host = await Hosts.StartAsync();
        var (_, child) = await SeedAsync(host);
        // The index as an older manifest, where the members' note was for everyone, wrote it.
        await Database.ExecuteAsync(host, "UPDATE aronia.search_documents SET tsv = tsv || to_tsvector('simple', 'zebramembernote') WHERE entry_id = $1::uuid", child);
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "article", "memberNote").Remove("visibility"));

        var step = Step(await PlanAsync(host), "memberNote");
        Assert.False((bool)step["consumerSafe"]!);
        Assert.False((bool)step["destructive"]!);
        Assert.Contains(step["actions"]!.AsArray(), a => (string?)a!["kind"] == "dropSearchDocuments" && (string?)a["type"] == "article");
        await SchemaPlanTests.ApplyAsync(host);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.search_documents WHERE tsv::text LIKE '%zebramember%'"));
        // The indexer builds them again, without it (it reads schema.applied from the event log, which may trail a moment).
        await host.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((await host.Query.GetJson("search?site=docs&q=open+summary")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Count == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the search documents are built again");
            await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            await Task.Delay(50, Ct);
        }
        Assert.Empty((await host.Query.GetJson($"search?site=docs&q={Secret}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        // Widening (the summary was for members only, now for everyone) lets more readers read it: destructive.
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "article", "summary")["visibility"] = new JsonArray("members"));
        var widen = Step(await PlanAsync(host), "summary");
        Assert.True((bool)widen["destructive"]!);
        Assert.True((bool)widen["consumerSafe"]!);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem((HttpStatusCode)428, "needs_confirmation", "destructiveSteps");
        await SchemaPlanTests.ApplyAsync(host, allowDestructive: true);
        Assert.Empty((await PlanAsync(host))["steps"]!.AsArray());
    }

    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static async Task<JsonNode> PlanAsync(AroniaTestHost host) => (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;

    private static JsonNode Step(JsonNode plan, string field) =>
        plan["steps"]!.AsArray().Single(s => (string?)s!["kind"] == "alterField" && (string?)s["field"] == field)!;

    [Fact]
    public async Task Field_fallback_does_not_make_an_answer_private_for_a_restricted_lender_the_selector_left_out()
    {
        await using var host = await Hosts.StartWithCanonicalAsync();
        var article = new JsonObject
        {
            ["type"] = "note", ["site"] = "canonical", ["locale"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Home", ["summary"] = "English summary" },
        };
        var id = await Entries.CreateAndPublishAsync(host, article);
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem" },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        // The nb document is public and has no summary value of its own; the en document it falls back to is members-only.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid AND locale = 'en'", id);

        var readers = host.Services.GetRequiredService<SiteReaders>();
        var scopes = host.Services.GetRequiredService<ReadScopes>();
        var registry = host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>();
        // A member reader whose response would otherwise be publicly cacheable (not a request with visitor groups, which is private anyway).
        async Task<ReadScope> MemberScopeAsync() => await scopes.CreateAsync(scopes.Site("canonical"),
            new QueryAccess(Reader.WithGroups(["members"]), ReadSource.Published, Personal: false), false, Ct);

        // Asking for the summary lends from the restricted en document: the answer carries restricted content.
        var withSummary = readers.Open(await MemberScopeAsync(), "nb", cancellationToken: Ct);
        var got = await withSummary.Query<Note>().Where("id", Guid.Parse(id)).Select(p => new { p.Summary }).ToListAsync(Ct);
        Assert.Equal("English summary", Assert.Single(got).Value.Summary);
        Assert.True(withSummary.Personal);

        // Asking only for the heading: the restricted lender only has the unselected, empty field, so it isn't read and the answer stays public.
        var headingOnly = readers.Open(await MemberScopeAsync(), "nb", cancellationToken: Ct);
        var heading = await headingOnly.Query<Note>().Where("id", Guid.Parse(id)).Select(p => new { p.Heading }).ToListAsync(Ct);
        Assert.Equal("Hjem", Assert.Single(heading).Value.Heading);
        Assert.False(headingOnly.Personal);
        Assert.False(heading[0].Document["fields"]!.AsObject().ContainsKey("summary"));

        // Without Select the same read still falls back on every field and carries restricted content.
        var whole = readers.Open(await MemberScopeAsync(), "nb", cancellationToken: Ct);
        var all = await whole.Query<Note>().Where("id", Guid.Parse(id)).ToListAsync(Ct);
        Assert.Equal("English summary", Assert.Single(all).Entry.Summary);
        Assert.True(whole.Personal);
    }
}
