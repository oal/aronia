using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Search;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A listing or a search is sorted and cut before its documents are written out (docs/spec/05-storage.md#read-model-query-api): Postgres makes a
/// statement's select list before it sorts, so a sort that no index gives would otherwise write out every document of the type, or every match, to return a
/// page. Counted in the plan, not timed. SQLite's counterpart is <c>ListingTests</c> in Aronia.Sqlite.Tests.
/// </summary>
public sealed partial class ListingCutTests
{
    private const int Pages = 200;

    private const int Limit = 5;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A document read from its column and written out, whole or cut. A sort value read from one is written out too.</summary>
    [GeneratedRegex(@"\bdoc\b.*::text\)*$")]
    private static partial Regex WrittenOut();

    /// <summary>The same for a search, whose documents are written out for the page's hits only, so not as the last thing of an expression.</summary>
    [GeneratedRegex(@"\bdoc\)?::text")]
    private static partial Regex WrittenOutWhere();

    [Fact]
    public async Task A_search_writes_out_the_documents_of_its_page_only()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' own plan; SQLite reads its page's documents by their keys.");
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await LatencyBenchmark.SeedAsync(host, Guid.Parse(root), Pages, 5, Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        await LatencyBenchmark.ExecuteAsync(host, "ANALYZE", Ct);
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var type = engine.Schema.FindType("landingPage")!;
        var cut = SelectParser.Parse("heading").CutFields(engine.Schema, [type], Reader.Anonymous);

        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var path = new NpgsqlCommand("SET search_path = aronia", connection))
        {
            await path.ExecuteNonQueryAsync(Ct);
        }
        foreach (var fields in new[] { null, cut })
        {
            foreach (var snippet in new[] { false, true })
            {
                foreach (var offset in new[] { 0, 3 })
                {
                    var query = new SearchQuery(ReadSource.Published, "main", "en", ["landingPage"], "page", null, Limit, QueryEngine.SearchFields(engine.Schema))
                    {
                        Cut = fields,
                        Snippet = snippet,
                        Offset = offset,
                    };
                    var (sql, parameters) = SearchSql.Compile(query);
                    var what = $"{(fields is null ? "whole" : "selected")}, snippet={snippet}, offset={offset}";
                    var written = await WrittenAsync(connection, sql, parameters, WrittenOutWhere());
                    Assert.True(written.Rows > 0, $"{what}: no document found written out in the plan:\n{written.Plan}");
                    Assert.True(written.Rows <= Limit + 1, $"{what}: {written.Rows} documents written out for a page of {Limit}:\n{written.Plan}");
                }
            }
        }
    }

    [Fact]
    public async Task A_listing_writes_out_the_documents_of_its_page_only()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' own plan; SQLite's counterpart is in ListingTests.");
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await LatencyBenchmark.SeedAsync(host, Guid.Parse(root), Pages, 5, Ct);
        await LatencyBenchmark.ExecuteAsync(host, "ANALYZE", Ct);
        // A few pages drafted, so the preview stack's relation has both branches.
        foreach (var id in (await host.Query.GetJson("entries?site=main&type=landingPage&limit=3")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())
        {
            (await Cs.PatchAsync(host, (string)id!["id"]!, null, new JsonObject { ["summary"] = "Drafted" })).Expect(HttpStatusCode.OK);
        }
        var engine = host.Services.GetRequiredService<QueryEngine>();
        var type = engine.Schema.FindType("landingPage")!;
        var cut = SelectParser.Parse("heading").CutFields(engine.Schema, [type], Reader.Anonymous);

        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var path = new NpgsqlCommand("SET search_path = aronia", connection))
        {
            await path.ExecuteNonQueryAsync(Ct);
        }
        ReadSource[] sources = [ReadSource.Published, new StackSource([StackSource.SharedLayer])];
        IReadOnlyList<string>[] chains = [["en"], ["nb", "en"]];
        foreach (var source in sources)
        {
            foreach (var chain in chains)
            {
                foreach (var sort in new[] { "-publishedAt", "-updatedAt", "title", "-readingMinutes" })
                {
                    foreach (var fields in new[] { null, cut })
                    {
                        var query = new DocumentQuery(source, "main", chain, ["landingPage"], null, QueryParser.ParseSort(sort, [type]), null, Limit) { Fields = fields };
                        var what = $"{source.GetType().Name}, {string.Join(",", chain)}, sort={sort}, {(fields is null ? "whole" : "selected")}";
                        var (page, _, parameters) = QuerySql.Compile(query);
                        var written = await WrittenAsync(connection, page, parameters, WrittenOut());
                        Assert.True(written.Rows > 0, $"{what}: no document found written out in the plan:\n{written.Plan}");
                        Assert.True(written.Rows <= Limit + 1, $"{what}: {written.Rows} documents written out for a page of {Limit}:\n{written.Plan}");
                    }
                }
            }
        }
    }

    /// <summary>The most times any node of a page's plan made a document's text, or ran the statement that cuts one.</summary>
    private static async Task<(long Rows, string Plan)> WrittenAsync(NpgsqlConnection connection, string page, IReadOnlyList<NpgsqlParameter> parameters, Regex writtenOut)
    {
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, VERBOSE, TIMING OFF, FORMAT JSON) " + page, connection);
        explain.Parameters.AddRange(parameters.Select(p => p.Clone()).ToArray());
        var plan = (string)(await explain.ExecuteScalarAsync(Ct))!;
        var most = 0L;
        void Walk(JsonNode node)
        {
            var written = node["Output"]?.AsArray().Any(o => writtenOut.IsMatch((string)o!)) ?? false;
            // A selection's fields are built by a subplan, which runs once for each document cut.
            var cutting = ((string?)node["Subplan Name"])?.StartsWith("SubPlan", StringComparison.Ordinal) == true
                && node.ToJsonString().Contains("jsonb_each", StringComparison.Ordinal);
            if (written || cutting)
            {
                most = Math.Max(most, (long)((double)node["Actual Rows"]! * (double)node["Actual Loops"]! + 0.5));
                if (cutting)
                {
                    most = Math.Max(most, (long)(double)node["Actual Loops"]!);
                }
            }
            foreach (var child in node["Plans"]?.AsArray() ?? [])
            {
                Walk(child!);
            }
        }
        Walk(JsonNode.Parse(plan)![0]!["Plan"]!);
        return (most, plan);
    }
}
