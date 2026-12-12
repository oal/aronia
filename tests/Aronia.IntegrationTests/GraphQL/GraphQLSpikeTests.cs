using System.Net;
using System.Text.Json.Nodes;
using Aronia.GraphQL;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>
/// The M9-A GraphQL spike (ADR 0017): Hot Chocolate's parser and validator in front of the query engine, which runs the
/// whole document. GraphQL compiles to the plan REST <c>select</c> makes, returns the same data and cache tags, and its
/// limits are the plan's, computed after variables are bound.
/// </summary>
public sealed class GraphQLSpikeTests
{
    /// <summary>06-api's ArticlePage query, on the sample model (no portraits or FAQ components there; a hero's link instead).</summary>
    public const string ArticlePage = """
        query ArticlePage($path: String!) {
          resolve(site: "main", path: $path) {
            __typename
            ... on EntryRoute {
              entry {
                __typename
                id
                ... on Article {
                  heading
                  date: publishedOn
                  kind
                  author { name }
                  tags { id sys { title url } }
                  sections {
                    __typename
                    ... on Hero { key headline callToAction { url ref { ... on LandingPage { heading } } } }
                    ... Quoted
                  }
                  body { json }
                  seo { title }
                  sys { url alternates { locale url } }
                }
              }
              breadcrumbs { title url }
            }
            ... on Redirect { location status }
          }
        }

        fragment Quoted on Quote { key text attribution }
        """;

    /// <summary>The same page through REST: what a person would write as select.</summary>
    public const string ArticlePageSelect = "heading,publishedOn,kind,author{name},tags,sections{...hero{headline,callToAction{heading}},...quote{text,attribution}},body,seo{title}";

    [Fact]
    public async Task The_sample_ArticlePage_query_returns_the_same_data_and_cache_tags_as_REST_resolve_with_select()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        const string path = "/journal/2027/layering-for-autumn-hikes";

        var body = await gql.RunAsync(ArticlePage, new JsonObject { ["path"] = path });
        Assert.Null(body["errors"]);
        var resolved = body["data"]!["resolve"]!;
        var rest = (await host.Query.GetJson($"sites/main/resolve?path={Uri.EscapeDataString(path)}&select={Uri.EscapeDataString(ArticlePageSelect)}")).Expect(HttpStatusCode.OK).Json;
        var entry = rest["entry"]!;
        var fields = entry["fields"]!;

        Assert.Equal("EntryRoute", (string?)resolved["__typename"]);
        var article = resolved["entry"]!;
        Assert.Equal("Article", (string?)article["__typename"]);
        Assert.Equal((string?)entry["id"], (string?)article["id"]);
        Assert.Equal((string?)fields["heading"], (string?)article["heading"]);
        Assert.Equal((string?)fields["publishedOn"], (string?)article["date"]);
        Assert.Equal("guide", (string?)article["kind"]);
        Assert.Equal((string?)fields["author"]!["fields"]!["name"], (string?)article["author"]!["name"]);
        Assert.Equal(fields["tags"]!.AsArray().Select(t => (string?)t!["sys"]!["title"]), article["tags"]!.AsArray().Select(t => (string?)t!["sys"]!["title"]));
        Assert.True(JsonNode.DeepEquals(fields["body"], article["body"]!["json"]));
        Assert.Equal((string?)fields["seo"]!["title"], (string?)article["seo"]!["title"]);
        Assert.Equal((string?)entry["sys"]!["url"], (string?)article["sys"]!["url"]);

        // Components by type, with the link's target expanded as REST expands it.
        var sections = article["sections"]!.AsArray();
        Assert.Equal(["Hero", "Quote"], sections.Select(s => (string?)s!["__typename"]));
        var restSections = fields["sections"]!.AsArray();
        Assert.Equal((string?)restSections[0]!["key"], (string?)sections[0]!["key"]);
        Assert.Equal((string?)restSections[0]!["fields"]!["headline"], (string?)sections[0]!["headline"]);
        Assert.Equal((string?)restSections[0]!["fields"]!["callToAction"]!["url"], (string?)sections[0]!["callToAction"]!["url"]);
        Assert.Equal((string?)restSections[0]!["fields"]!["callToAction"]!["ref"]!["fields"]!["heading"], (string?)sections[0]!["callToAction"]!["ref"]!["heading"]);
        Assert.Equal("Halvard Outdoor", (string?)sections[0]!["callToAction"]!["ref"]!["heading"]);
        Assert.Equal((string?)restSections[1]!["fields"]!["text"], (string?)sections[1]!["text"]);
        Assert.Equal((string?)restSections[1]!["fields"]!["attribution"], (string?)sections[1]!["attribution"]);

        Assert.Equal(rest["breadcrumbs"]!.AsArray().Select(b => (string?)b!["sys"]!["url"]), resolved["breadcrumbs"]!.AsArray().Select(b => (string?)b!["url"]));

        // The same cache tags: the article, its expanded author, the link target expanded in the hero, the anchor its URL hangs off.
        var restTags = rest["meta"]!["cacheTags"]!.AsArray().Select(t => (string)t!).Order(StringComparer.Ordinal).ToList();
        var tags = body["extensions"]!["cacheTags"]!.AsArray().Select(t => (string)t!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(restTags, tags);
        Assert.Contains($"e:{SampleContent.Id("ingrid")}", tags);
        Assert.Contains($"e:{SampleContent.Id("home")}", tags);
    }

    [Fact]
    public async Task A_document_compiles_to_the_plan_REST_select_makes()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var compiled = Assert.Single(gql.Executor.Compile(new GraphQLRequest(ArticlePage, null, new JsonObject { ["path"] = "/" })));
        Assert.Equal("resolve", compiled.Root);
        // Per entry type (the resolved type picks its fragment), fragments, aliases and named fragments folded in, sorted canonically.
        Assert.Equal("sys,...article{author{name},body,heading,kind,publishedOn,sections{...hero{callToAction{sys,...landingPage{heading}},headline},...quote{attribution,text}},seo{title},tags}",
            compiled.Select);

        // REST takes that plan's select text as it is, and gives what the hand-written select gives.
        var viaPlan = (await host.Query.GetJson($"sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes&select={Uri.EscapeDataString(compiled.Select!)}")).Expect(HttpStatusCode.OK).Json;
        var byHand = (await host.Query.GetJson($"sites/main/resolve?path=/journal/2027/layering-for-autumn-hikes&select={Uri.EscapeDataString(ArticlePageSelect)}")).Expect(HttpStatusCode.OK).Json;
        Assert.True(JsonNode.DeepEquals(byHand["entry"]!["fields"], viaPlan["entry"]!["fields"]), viaPlan["entry"]!["fields"]!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(byHand["meta"], viaPlan["meta"]));

        // Selecting only what a stub carries keeps a reference a stub (no expansion, no tag), as a field without a sub-select does in REST.
        var stubs = Assert.Single(gql.Executor.Compile(new GraphQLRequest("{ articles { nodes { heading author { id sys { title } } tags { sys { url } } } } }")));
        Assert.Equal("author,heading,tags", stubs.Select);
    }

    [Fact]
    public async Task A_listing_filters_sorts_and_pages_like_REST_entries()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        const string query = """
            query Recent($since: Date!, $first: Int, $after: String) {
              articles(where: { publishedOn: { gte: $since } }, sort: [publishedOn_DESC], first: $first, after: $after) {
                nodes { __typename heading author { name } }
                pageInfo { endCursor hasNextPage }
                total: totalCount
              }
            }
            """;
        var first = await gql.RunAsync(query, new JsonObject { ["since"] = "2027-01-01", ["first"] = 1 });
        Assert.Null(first["errors"]);
        var page = first["data"]!["articles"]!;
        Assert.Equal(["Layering for autumn hikes"], page["nodes"]!.AsArray().Select(n => (string?)n!["heading"]));
        Assert.Equal("Ingrid Haugland", (string?)page["nodes"]![0]!["author"]!["name"]);
        Assert.True((bool)page["pageInfo"]!["hasNextPage"]!);
        Assert.Equal(2, (long)page["total"]!);

        // REST, the same listing: the same item, the same cursor, the same tags.
        var rest = (await host.Query.GetJson("entries?site=main&type=article&where[publishedOn][gte]=2027-01-01&sort=-publishedOn&limit=1&count=exact&select=heading,author{name}"))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal((string?)rest["next"], (string?)page["pageInfo"]!["endCursor"]);
        Assert.Equal(rest["meta"]!["cacheTags"]!.AsArray().Select(t => (string?)t).Order(StringComparer.Ordinal),
            first["extensions"]!["cacheTags"]!.AsArray().Select(t => (string?)t).Order(StringComparer.Ordinal));

        var second = await gql.RunAsync(query, new JsonObject { ["since"] = "2027-01-01", ["first"] = 1, ["after"] = (string?)page["pageInfo"]!["endCursor"] });
        Assert.Equal(["A long day on the ridge"], second["data"]!["articles"]!["nodes"]!.AsArray().Select(n => (string?)n!["heading"]));
        Assert.False((bool)second["data"]!["articles"]!["pageInfo"]!["hasNextPage"]!);
    }

    [Fact]
    public async Task Limits_come_from_the_plan_after_variables_are_bound()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);

        // Page size: a variable can't ask for more than REST's limit allows.
        var huge = await gql.RunAsync("query Q($n: Int) { articles(first: $n) { nodes { heading } } }", new JsonObject { ["n"] = 100_000 });
        var error = huge["errors"]![0]!;
        Assert.Equal("badInput", (string?)error["extensions"]!["reason"]);
        Assert.Equal(["articles"], error["path"]!.AsArray().Select(p => (string?)p));
        Assert.Null(huge["data"]!["articles"]);

        // Expansion depth: a branch a variable switches on (@include) is checked like any other: three levels at most.
        const string deep = """
            query Deep($deep: Boolean!) {
              articles(first: 1) { nodes { heading sections { ... on Hero { callToAction { ref { ... on Article { sections { ... on Hero { callToAction { ref {
                ... on Article { sections { ... on Hero { callToAction { ref { ... on Article { heading author @include(if: $deep) { name } } } } } } } } } } } } } } } } } }
            }
            """;
        var shallow = await gql.RunAsync(deep, new JsonObject { ["deep"] = false });
        Assert.True(shallow["errors"] is null, shallow.ToJsonString());
        var tooDeep = await gql.RunAsync(deep, new JsonObject { ["deep"] = true });
        Assert.Equal("badSelect", (string?)tooDeep["errors"]![0]!["extensions"]!["reason"]);
        Assert.Contains("4 levels deep", (string?)tooDeep["errors"]![0]!["message"], StringComparison.Ordinal);
        Assert.Null(tooDeep["data"]!["articles"]);

        // A filter a variable carries is coerced against its input type (only [Filterable] fields are in it) before anything runs.
        var unfiltered = await gql.RunAsync("query Q($w: ArticleWhere) { articles(where: $w) { nodes { heading } } }", new JsonObject { ["w"] = new JsonObject { ["heading"] = new JsonObject { ["eq"] = "x" } } });
        Assert.Equal("badVariables", (string?)unfiltered["errors"]![0]!["extensions"]!["reason"]);
        Assert.Contains("'heading'", (string?)unfiltered["errors"]![0]!["message"], StringComparison.Ordinal);
        Assert.Equal(1, (int)unfiltered["errors"]![0]!["locations"]![0]!["line"]!);
        Assert.Null(unfiltered["data"]);

        // Aliases can't multiply root fields past a batch's count.
        var many = string.Join(" ", Enumerable.Range(0, gql.Executor.Options.MaxRootFields + 1).Select(i => $"a{i}: articles(first: 1) {{ nodes {{ heading }} }}"));
        var refused = await gql.RunAsync("{ " + many + " }");
        Assert.Equal("tooComplex", (string?)refused["errors"]![0]!["extensions"]!["reason"]);
        Assert.Null(refused["data"]);

        // A required variable must be given.
        var missing = await gql.RunAsync(ArticlePage);
        Assert.Contains("$path", (string?)missing["errors"]![0]!["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_documents_are_refused_by_the_validator_before_anything_runs()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var unknown = await gql.RunAsync("{ articles { nodes { nope } } }");
        Assert.Null(unknown["data"]);
        Assert.Contains("nope", (string?)unknown["errors"]![0]!["message"], StringComparison.Ordinal);
        var wrongType = await gql.RunAsync("query Q($n: String) { articles(first: $n) { nodes { heading } } }", new JsonObject { ["n"] = "5" });
        Assert.Equal("badDocument", (string?)wrongType["errors"]![0]!["extensions"]!["reason"]);
        var interfaceField = await gql.RunAsync("{ entry(id: \"0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01\") { heading } }");
        Assert.Contains("heading", (string?)interfaceField["errors"]![0]!["message"], StringComparison.Ordinal);
        var syntax = await gql.RunAsync("{ articles { ");
        Assert.Equal("badDocument", (string?)syntax["errors"]![0]!["extensions"]!["reason"]);
        Assert.NotNull(syntax["errors"]![0]!["locations"]);
        var mutation = await gql.RunAsync("mutation { publish }");
        Assert.NotNull(mutation["errors"]);
    }

    [Fact]
    public async Task Entries_singletons_redirects_and_misses_answer_through_the_same_engine()
    {
        await using var host = await SampleContent.StartAsync();
        var gql = new GraphQLHarness(host);
        var body = await gql.RunAsync($$"""
            {
              author: entry(id: "{{SampleContent.Id("ingrid")}}") { __typename ... on Author { name bio } }
              settings: siteSettings { newsPage { heading sys { url } } }
              menu(key: "main") { key items { key label link { url } } }
              missing: resolve(path: "/nothing/here") { __typename }
            }
            """);
        Assert.Equal("Author", (string?)body["data"]!["author"]!["__typename"]);
        Assert.Equal("Ingrid Haugland", (string?)body["data"]!["author"]!["name"]);
        Assert.Equal("Journal", (string?)body["data"]!["settings"]!["newsPage"]!["heading"]);
        Assert.Equal("/journal", (string?)body["data"]!["settings"]!["newsPage"]!["sys"]!["url"]);
        Assert.Equal("main", (string?)body["data"]!["menu"]!["key"]);
        Assert.Equal("journal", (string?)body["data"]!["menu"]!["items"]![0]!["key"]);
        Assert.Equal("/journal", (string?)body["data"]!["menu"]!["items"]![0]!["link"]!["url"]);
        // A miss is the root field's error (the problem's code and reason), with the tags that would purge it.
        Assert.Null(body["data"]!["missing"]);
        var miss = body["errors"]!.AsArray().Single()!;
        Assert.Equal(["missing"], miss["path"]!.AsArray().Select(p => (string?)p));
        Assert.Equal("not_found", (string?)miss["extensions"]!["code"]);
        Assert.Equal("route", (string?)miss["extensions"]!["reason"]);
        var tags = body["extensions"]!["cacheTags"]!.AsArray().Select(t => (string?)t).ToList();
        Assert.Contains("r:main:en", tags);
        Assert.Contains("s:main", tags);
        Assert.Contains($"e:{SampleContent.Id("ingrid")}", tags);
    }
}
