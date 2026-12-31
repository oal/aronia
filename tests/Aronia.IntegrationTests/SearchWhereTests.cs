using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Reading;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A search's <c>where</c> (docs/spec/06-api.md#preview-stacks-batch-and-search, issue #510): the listing's filter applied to the documents
/// before candidates are chosen, on every surface, paged by a cursor bound to it, on published content and a preview
/// stack.
/// </summary>
public sealed class SearchWhereTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<string> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!).Order(StringComparer.Ordinal)];

    private static List<string> Set(params string[] ids) => [.. ids.Order(StringComparer.Ordinal)];

    private static async Task IndexAsync(AroniaTestHost host) =>
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);

    private static async Task<string> MemberTokenAsync(AroniaTestHost host) =>
        (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Members", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;

    [Fact]
    public async Task Where_filters_search_across_surfaces_and_a_cursor_is_bound_to_it()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Query:CursorKey"] = "a test key" });
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        async Task<string> Article(string slug, string heading, string publishedOn) =>
            await Entries.CreateAndPublishAsync(host, Entries.Article(slug, heading, author, parent: root, extra: new JsonObject
            {
                ["summary"] = $"Bike note {slug}",
                ["publishedOn"] = publishedOn,
            }));
        var a = await Article("a", "Bike basics", "2027-01-01");
        var b = await Article("b", "Bike routes", "2027-02-01");
        var c = await Article("c", "Bike gear", "2027-03-01");
        var d = await Article("d", "Bike history", "2026-06-01");
        await IndexAsync(host);

        const string filtered = "search?site=docs&type=article&q=bike&limit=50&where[publishedOn][gte]=2027-02-01";
        var rest = (await host.Query.GetJson(filtered)).Expect(HttpStatusCode.OK);
        Assert.Equal(Set(b, c), Ids(rest.Json));
        Assert.Equal(Set(a, b, c, d), Ids((await host.Query.GetJson("search?site=docs&type=article&q=bike&limit=50")).Expect(HttpStatusCode.OK).Json));

        // Prefix and GraphQL answer the same, and batch carries the where as JSON.
        Assert.Equal(Set(b, c), Ids((await host.Query.GetJson("search?site=docs&type=article&q=bi&prefix=true&limit=50&where[publishedOn][gte]=2027-02-01"))
            .Expect(HttpStatusCode.OK).Json));
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["found"] = new JsonObject
            {
                ["search"] = new JsonObject
                {
                    ["site"] = "docs", ["type"] = "article", ["q"] = "bike", ["limit"] = 50,
                    ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-02-01" } },
                },
            },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(rest.Json["items"]!.ToJsonString(), batch["found"]!["items"]!.ToJsonString());
        var graphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ search(site: "docs", types: [article], q: "bike", where: { ancestor: { eq: "{{root}}" } }, first: 50) { nodes { id } } }""",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(graphql["errors"]);
        var graphqlIds = Set([.. graphql["data"]!["search"]!["nodes"]!.AsArray().Select(n => (string)n!["id"]!)]);
        var restAncestor = (await host.Query.GetJson($"search?site=docs&type=article&q=bike&limit=50&where[ancestor]={root}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Set(a, b, c, d), graphqlIds);
        Assert.Equal(graphqlIds, Ids(restAncestor));

        // The total counts the filtered matches, in REST, batch and GraphQL, and past the end still gives it.
        var counted = (await host.Query.GetJson(filtered + "&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Set(b, c), Ids(counted));
        Assert.Equal(("exact", 2L), ((string?)counted["totalKind"], (long?)counted["total"]));
        var past = (await host.Query.GetJson(filtered + "&offset=10&count=exact")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Ids(past));
        Assert.Null(past["next"]);
        Assert.Equal(("exact", 2L), ((string?)past["totalKind"], (long?)past["total"]));
        var batchPast = (await host.Query.PostJson("batch", new JsonObject
        {
            ["past"] = new JsonObject
            {
                ["search"] = new JsonObject
                {
                    ["site"] = "docs", ["type"] = "article", ["q"] = "bike", ["limit"] = 50, ["offset"] = 10, ["count"] = "exact",
                    ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-02-01" } },
                },
            },
        })).Expect(HttpStatusCode.OK).Json["past"]!.AsObject();
        Assert.Equal(("exact", 2L), ((string?)batchPast["totalKind"], (long?)batchPast["total"]));
        Assert.Empty(Ids(batchPast));
        var graphqlCounted = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = $$"""{ search(site: "docs", types: [article], q: "bike", where: { ancestor: { eq: "{{root}}" } }, first: 1, offset: 10) { nodes { id } pageInfo { hasNextPage } totalCount totalKind } }""",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(graphqlCounted["errors"]);
        var searchConnection = graphqlCounted["data"]!["search"]!;
        Assert.Empty(searchConnection["nodes"]!.AsArray());
        Assert.False((bool)searchConnection["pageInfo"]!["hasNextPage"]!);
        Assert.Equal(("EXACT", 4L), ((string?)searchConnection["totalKind"], (long?)searchConnection["totalCount"]));

        // Typed reads filter the same, and a selector may be combined with Where either way.
        var reader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "docs" }, cancellationToken: Ct);
        var typed = await reader.Search<Article>("bike")
            .Where(x => x.PublishedOn, Is.AtLeast, new DateOnly(2027, 2, 1))
            .Select(x => x.Heading)
            .ToListAsync(Ct);
        Assert.Equal(Set("Bike routes", "Bike gear"), [.. typed.Select(h => h.Entry.Value).Order(StringComparer.Ordinal)]);
        Assert.Equal(2, typed.Count);
        Assert.False(reader.Personal);
        var projected = await reader.Search<Article>("bike")
            .Select(x => x.Heading)
            .Where(x => x.PublishedOn, Is.AtLeast, new DateOnly(2027, 2, 1))
            .ToListAsync(Ct);
        Assert.Equal(Set("Bike routes", "Bike gear"), [.. projected.Select(h => h.Entry.Value).Order(StringComparer.Ordinal)]);

        // Paging stays in the filtered query; another where refuses the cursor.
        var first = (await host.Query.GetJson("search?site=docs&type=article&q=bike&limit=1&where[publishedOn][gte]=2027-02-01")).Expect(HttpStatusCode.OK).Json;
        Assert.Single(first["items"]!.AsArray());
        var cursor = Uri.EscapeDataString((string)first["next"]!);
        var second = (await host.Query.GetJson($"search?site=docs&type=article&q=bike&limit=1&where[publishedOn][gte]=2027-02-01&cursor={cursor}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Set(b, c), Set([.. Ids(first), .. Ids(second)]));
        (await host.Query.GetJson($"search?site=docs&type=article&q=bike&limit=1&where[publishedOn][gte]=2027-03-01&cursor={cursor}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badCursor");

        // A search without a where has the fingerprint it had before where existed: its cursor still decodes.
        var plain = (await host.Query.GetJson("search?site=docs&type=article&q=bike&limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.True(QueryCursor.Matches((string)plain["next"]!, QueryCursor.Fingerprint("docs", "en", "article", "bike", "search"), SHA256.HashData("a test key"u8)));

        // A filter on a field some queried types lack or that isn't [Filterable] is refused as for a listing.
        (await host.Query.GetJson($"search?site=docs&type=article,author&q=bike&where[tags][contains]={c}")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
        (await host.Query.GetJson("search?site=docs&type=article&q=bike&where[heading][eq]=Bike%20basics")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
        (await host.Query.GetJson("search?site=docs&q=bike&where[publishedOn][gte]=2027-02-01")).Problem(HttpStatusCode.BadRequest, "usage", "notFilterable");
    }

    [Fact]
    public async Task Where_checks_hidden_fields_and_restricted_entries()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var open = await Entries.CreateAndPublishAsync(host, Entries.Article("open", "Bike open", author, parent: root, extra: new JsonObject { ["summary"] = "Bike open" }));
        var secret = await Entries.CreateAndPublishAsync(host, Entries.Article("secret", "Bike secret", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Bike secret",
            ["memberNote"] = "Members secret",
        }));
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", secret);
        await IndexAsync(host);

        // Anonymous reads the public article only; a member also reads the restricted one, and the answer is private.
        var anonymous = (await host.Query.GetJson("search?site=docs&type=article&q=bike&where[publishedOn][gte]=2027-01-01")).Expect(HttpStatusCode.OK);
        Assert.Equal(Set(open), Ids(anonymous.Json));
        var token = await MemberTokenAsync(host);
        var member = (await host.Query.GetJson("search?site=docs&type=article&q=bike&where[publishedOn][gte]=2027-01-01", PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(Set(open, secret), Ids(member.Json));
        Assert.True(member.Response.Headers.CacheControl!.Private);

        // A field with a visibility is refused for a reader it doesn't admit, here or in a batch.
        (await host.Query.GetJson("search?site=docs&type=article&q=bike&where[memberNote][eq]=Members%20secret")).Problem(HttpStatusCode.BadRequest, "usage", "fieldHidden");
        var batch = (await host.Query.PostJson("batch", new JsonObject
        {
            ["refused"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["type"] = "article", ["q"] = "bike", ["where"] = new JsonObject { ["memberNote"] = "Members secret" } } },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("fieldHidden", (string?)batch["refused"]!["reason"]);
        var admitted = (await host.Query.GetJson("search?site=docs&type=article&q=bike&where[memberNote][eq]=Members%20secret", PreviewTests.With(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(Set(secret), Ids(admitted.Json));
        Assert.True(admitted.Response.Headers.CacheControl!.Private);

        // Typed search refuses a hidden field for a reader it doesn't admit, and allows the member where admitted.
        var readers = host.Services.GetRequiredService<SiteReaders>();
        var anonymousSite = await readers.OpenAsync(new ReadRequest { Site = "docs" }, cancellationToken: Ct);
        var refusedTyped = await Assert.ThrowsAsync<ProblemException>(() =>
            anonymousSite.Search<Article>("bike").Where(a => a.MemberNote, "Members secret").ToListAsync(Ct));
        Assert.Equal("fieldHidden", refusedTyped.Problem.Reason);
        var members = await readers.OpenAsync(new ReadRequest { Site = "docs", VisitorGroups = ["members"] }, cancellationToken: Ct);
        var memberTyped = await members.Search<Article>("bike").Where(a => a.MemberNote, "Members secret").ToListAsync(Ct);
        Assert.Equal([secret], memberTyped.Select(h => h.Entry.Id.ToString()).ToList());

        // GraphQL search's where takes the system fields of EntryWhere (as entries does); hidden content fields are
        // refused by validation there, and a listing naming one is still fieldHidden.
        var searchGraphql = await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = """{ search(site: "docs", types: [article], q: "bike", where: { memberNote: { eq: "Members secret" } }) { nodes { id } } }""",
        });
        Assert.Equal("badDocument", (string?)searchGraphql.Json["errors"]![0]!["extensions"]!["reason"]);
        var listingGraphql = (await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = """{ articles(site: "docs", where: { memberNote: { eq: "Members secret" } }) { nodes { id } } }""",
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("fieldHidden", (string?)listingGraphql["errors"]![0]!["extensions"]!["reason"]);

        // A filter on a reference to an entry the reader can't see answers as a listing does.
        var hiddenAuthor = await Entries.CreateAndPublishAsync(host, Entries.Author("Hidden"));
        await Entries.CreateAndPublishAsync(host, Entries.Article("referrer", "Bike referrer", hiddenAuthor, parent: root, extra: new JsonObject
        {
            ["summary"] = "Bike referrer",
        }));
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", hiddenAuthor);
        await IndexAsync(host);
        var referencedSearch = (await host.Query.GetJson($"search?site=docs&type=article&q=bike&where[author][eq]={hiddenAuthor}")).Expect(HttpStatusCode.OK).Json;
        var referencedList = (await host.Query.GetJson($"entries?site=docs&type=article&where[author][eq]={hiddenAuthor}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Ids(referencedList), Ids(referencedSearch));
    }

    [Fact]
    public async Task A_preview_stack_filters_on_the_fields_it_overrides()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var a = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "Bike a", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-01-01" }));
        var b = await Entries.CreateAndPublishAsync(host, Entries.Article("b", "Bike b", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-02-01" }));
        await IndexAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, a, changeset, new JsonObject { ["publishedOn"] = "2028-01-01" })).Expect(HttpStatusCode.OK);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);

        async Task<List<string>> FindAsync(string query, string? preview = null) =>
            Ids((await host.Query.GetJson("search?site=docs&type=article&q=bike&limit=50&" + query,
                preview is null ? null : PreviewTests.With(preview))).Expect(HttpStatusCode.OK).Json);

        Assert.Equal([a], await FindAsync("where[publishedOn][gte]=2028-01-01", token));
        Assert.Equal([b], await FindAsync("where[publishedOn][lt]=2028-01-01", token));
        Assert.Equal([b], await FindAsync("prefix=true&snippet=true&where[publishedOn][lt]=2028-01-01", token));
        Assert.Empty(await FindAsync("where[publishedOn][gte]=2028-01-01"));
        Assert.Equal(Set(a, b), await FindAsync($"where[author]={author}", token));
        Assert.Equal(Set(a, b), await FindAsync($"snippet=true&where[author]={author}"));
    }

    [Fact]
    public async Task Search_where_supports_or_and_not_and_caps_terms()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var a = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "Bike a", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-01-01" }));
        var b = await Entries.CreateAndPublishAsync(host, Entries.Article("b", "Bike b", author, parent: root, extra: new JsonObject { ["publishedOn"] = "2027-02-01" }));
        await IndexAsync(host);

        async Task<JsonNode> BatchAsync(JsonObject where)
        {
            var reply = (await host.Query.PostJson("batch", new JsonObject
            {
                ["found"] = new JsonObject { ["search"] = new JsonObject { ["site"] = "docs", ["type"] = "article", ["q"] = "bike", ["where"] = where } },
            })).Expect(HttpStatusCode.OK).Json;
            return reply["found"]!;
        }
        JsonObject On(string op, string date) => new() { ["publishedOn"] = new JsonObject { [op] = date } };

        var both = new JsonObject { ["or"] = new JsonArray(On("eq", "2027-01-01"), new JsonObject { ["not"] = On("lt", "2027-02-01") }) };
        Assert.Equal(Set(a, b), Ids((await BatchAsync(both)).AsObject()));
        // An or beside the visibility and text predicates must not widen them.
        Assert.Equal([b], Ids((await BatchAsync(new JsonObject { ["not"] = new JsonObject { ["or"] = new JsonArray(On("eq", "2027-01-01"), On("eq", "2030-01-01")) } })).AsObject()));

        var tooMany = new JsonObject { ["or"] = new JsonArray([.. Enumerable.Range(0, 1001).Select(_ => (JsonNode)On("eq", "2027-01-01"))]) };
        var refused = await BatchAsync(tooMany);
        Assert.Null(refused["items"]);
        Assert.Equal("tooComplex", (string?)refused["reason"]);
        var allowed = new JsonObject { ["or"] = new JsonArray([.. Enumerable.Range(0, 300).Select(_ => (JsonNode)On("eq", "2027-01-01"))]) };
        Assert.Equal([a], Ids((await BatchAsync(allowed)).AsObject()));

        // A restricted entry named in an or is still hidden by visibility.
        var restricted = await Entries.CreateAndPublishAsync(host, Entries.Article("r", "Bike r", author, parent: root));
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = $1::uuid", restricted);
        await IndexAsync(host);
        var orRestricted = (await host.Query.GetJson($"search?site=docs&type=article&q=bike&limit=50&where[or][0][ancestor]={root}&where[or][1][id]={restricted}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(Set(a, b), Ids(orRestricted));
    }

    [Fact]
    public async Task Search_where_matches_a_listing_for_bad_inputs()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        await Entries.CreateAndPublishAsync(host, Entries.Article("a", "Bike a", author, parent: root));
        await IndexAsync(host);
        foreach (var bad in new[] { "&where[publishedOn][gte]=nope", "&where[publishedOn][zz]=1", "&where=1", "&where[nope]=1", "&where[ancestor]=x" })
        {
            var search = await host.Query.GetJson("search?site=docs&type=article&q=bike" + bad);
            var listing = await host.Query.GetJson("entries?site=docs&type=article" + bad);
            Assert.Equal(((int)listing.Status, (string?)listing.Json["reason"], (string?)listing.Json["code"]), ((int)search.Status, (string?)search.Json["reason"], (string?)search.Json["code"]));
        }
    }

    [Fact]
    public async Task Where_ancestor_filters_search_in_a_preview_stack()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Bike home", author, extra: new JsonObject { ["summary"] = "Bike home" }));
        var a = await Entries.CreateAndPublishAsync(host, Entries.Article("a", "Bike a", author, parent: root, extra: new JsonObject { ["summary"] = "Bike a" }));
        var a1 = await Entries.CreateAndPublishAsync(host, Entries.Article("a1", "Bike a1", author, parent: a, extra: new JsonObject { ["summary"] = "Bike a1" }));
        var b = await Entries.CreateAndPublishAsync(host, Entries.Article("b", "Bike b", author, parent: root, extra: new JsonObject { ["summary"] = "Bike b" }));
        await IndexAsync(host);

        var changeset = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, a1, new JsonObject { ["parent"] = b, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        var draft = Entries.Article("drafted", "Bike drafted", author, parent: a, extra: new JsonObject { ["summary"] = "Bike drafted" });
        draft["changeset"] = changeset;
        var fresh = await Entries.CreateAsync(host, draft);
        var token = await PreviewTests.PreviewTokenAsync(host, "docs", shared: false, changeset);

        async Task<List<string>> BelowAsync(string ancestor, string? preview = null) =>
            Ids((await host.Query.GetJson($"search?site=docs&type=article&q=bike&limit=50&where[ancestor]={ancestor}",
                preview is null ? null : PreviewTests.With(preview))).Expect(HttpStatusCode.OK).Json);

        // Published: a1 is below a. In the stack it moved to b and a draft page sits below a.
        Assert.Equal(Set(a1), await BelowAsync(a));
        Assert.Equal(Set(fresh), await BelowAsync(a, token));
        Assert.Equal(Set(a1), await BelowAsync(b, token));
        Assert.Equal(Set(a, a1, b), await BelowAsync(root));
        Assert.Equal(Set(a, a1, b, fresh), await BelowAsync(root, token));
    }

    /// <summary>
    /// A search without <c>where</c> still runs with its own plan: the full-text GIN index on <c>tsv</c>, the newest
    /// entries first, and no filter predicate added to the statement.
    /// </summary>
    [Fact]
    public async Task Search_without_where_uses_the_full_text_index()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "EXPLAIN is a Postgres check; SQLite's own SearchTests cover query plans there.");
        await using var host = await Hosts.StartAsync();
        await Database.ExecuteAsync(host, """
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                SELECT uuidv7(), 'article', 'docs', 'active', now(), '{"kind":"system","id":"seed"}' FROM generate_series(1, 200) RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article', '{"sys":{"title":"Common words"},"fields":{"heading":"Common words"}}', 'seed', now(), 'seed' FROM e;
            WITH e AS (
                INSERT INTO aronia.entries (id, type, site_id, lifecycle, created_at, created_by)
                VALUES (uuidv7(), 'article', 'docs', 'active', now(), '{"kind":"system","id":"seed"}') RETURNING id)
            INSERT INTO aronia.published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'docs', id, 'en', 'article', '{"sys":{"title":"Unicorn"},"fields":{"heading":"Unicorn"}}', 'seed', now(), 'seed' FROM e;
            """);
        await IndexAsync(host);
        await Database.ExecuteAsync(host, "ANALYZE aronia.search_documents; ANALYZE aronia.published_documents");

        var schema = host.Services.GetRequiredService<QueryEngine>().Schema;
        var query = new SearchQuery(ReadSource.Published, "docs", "en", ["article"], "unicorn", ["public"], 50, QueryEngine.SearchFields(schema));
        var (sql, parameters) = SearchSql.Compile(query);
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var setup = new NpgsqlCommand("SET search_path = aronia", connection))
        {
            await setup.ExecuteNonQueryAsync(Ct);
        }
        await using var command = new NpgsqlCommand("EXPLAIN " + sql, connection);
        command.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
        var plan = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            plan.Add(reader.GetString(0));
        }
        var text = string.Join("\n", plan);
        Assert.Contains("search_documents_tsv", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on search_documents", text, StringComparison.Ordinal);
    }
}
