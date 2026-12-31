using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Forms;
using Aronia.Operations;
using Aronia.Statistics;

namespace Aronia.IntegrationTests;

/// <summary>
/// The committed OpenAPI document (docs/openapi/authoring.v1.json) is what the catalog generates. After an intended
/// change to an operation, regenerate it with <c>ARONIA_UPDATE_SNAPSHOTS=1</c> and review the diff (CI does the same
/// and fails on a difference).
/// </summary>
public sealed class OpenApiTests
{
    /// <summary>The core's operations and the statistics and forms modules': what the document and the typed client describe.</summary>
    private static OperationCatalog Catalog() => new([.. CoreOperations.Descriptors, .. StatisticsOperations.Descriptors, .. FormsOperations.Descriptors],
        [StatisticsJsonContext.Default, FormsJsonContext.Default]);

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }

    [Fact]
    public void The_committed_openapi_document_is_current()
    {
        var generated = OpenApiDocument.Build(Catalog()).ToJsonString(OpenApiDocument.WriteOptions) + "\n";
        var path = Path.Combine(RepoRoot(), "docs", "openapi", "authoring.v1.json");
        if (Environment.GetEnvironmentVariable("ARONIA_UPDATE_SNAPSHOTS") == "1")
        {
            File.WriteAllText(path, generated);
        }
        Assert.True(File.Exists(path), "docs/openapi/authoring.v1.json is missing; run the tests with ARONIA_UPDATE_SNAPSHOTS=1.");
        Assert.True(File.ReadAllText(path).ReplaceLineEndings("\n") == generated,
            "docs/openapi/authoring.v1.json is stale: run the tests with ARONIA_UPDATE_SNAPSHOTS=1 and commit the diff.");
    }

    [Fact]
    public void The_committed_query_api_document_is_current()
    {
        var generated = QueryOpenApi.Build().ToJsonString(OpenApiDocument.WriteOptions) + "\n";
        var path = Path.Combine(RepoRoot(), "docs", "openapi", "query.v1.json");
        if (Environment.GetEnvironmentVariable("ARONIA_UPDATE_SNAPSHOTS") == "1")
        {
            File.WriteAllText(path, generated);
        }
        Assert.True(File.Exists(path), "docs/openapi/query.v1.json is missing; run the tests with ARONIA_UPDATE_SNAPSHOTS=1.");
        Assert.True(File.ReadAllText(path).ReplaceLineEndings("\n") == generated,
            "docs/openapi/query.v1.json is stale: run the tests with ARONIA_UPDATE_SNAPSHOTS=1 and commit the diff.");
        var document = QueryOpenApi.Build();
        foreach (var reference in Refs(document))
        {
            Assert.NotNull(document["components"]!["schemas"]![reference.Split('/')[^1]]);
        }
        Assert.NotNull(document["paths"]!["/entries"]!["get"]);
    }

    [Fact]
    public void Every_operation_has_a_path_typed_responses_and_its_reasons()
    {
        var catalog = Catalog();
        var document = OpenApiDocument.Build(catalog);
        Assert.Equal("3.1.1", (string?)document["openapi"]);
        foreach (var operation in catalog.Operations)
        {
            var http = operation.Http!;
            var item = document["paths"]![$"/{http.Path}"]![http.Method.ToLowerInvariant()]!;
            Assert.Equal(operation.Name, (string?)item["operationId"]);
            Assert.Equal("#/components/schemas/Problem", (string?)item["responses"]!["default"]!["content"]!["application/problem+json"]!["schema"]!["$ref"]);
            Assert.NotNull(item["responses"]![http.SuccessStatus.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            Assert.Equal(operation.Metadata.Reasons.Count, item["x-aronia-reasons"]!.AsArray().Count);
        }
        // A module's operations say whose they are, and the document says what that means.
        foreach (var (module, descriptors) in new[]
        {
            ("statistics", StatisticsOperations.Descriptors),
            ("forms", FormsOperations.Descriptors),
        })
        {
            Assert.Equal(descriptors.Select(d => d.Name).Order(StringComparer.Ordinal),
                document["paths"]!.AsObject().SelectMany(p => p.Value!.AsObject()).Where(o => (string?)o.Value!["x-aronia-module"] == module)
                    .Select(o => (string?)o.Value!["operationId"]).Order(StringComparer.Ordinal));
        }
        Assert.Contains("x-aronia-module", (string?)document["info"]!["description"], StringComparison.Ordinal);
        Assert.DoesNotContain("x-aronia-module", OpenApiDocument.Build(new OperationCatalog(CoreOperations.Descriptors)).ToJsonString(), StringComparison.Ordinal);
        // If-Match is an entry's draft revision or a changeset's version, and each says its own.
        string? IfMatch(string path, string method) => (string?)document["paths"]![path]![method]!["parameters"]!.AsArray()
            .SingleOrDefault(p => (string?)p!["name"] == "If-Match")?["description"];
        Assert.Contains("fills baseRevision", IfMatch("/entries/{entry}", "patch"), StringComparison.Ordinal);
        Assert.Equal("The changeset version the change is based on; fills version.", IfMatch("/changesets/{changeset}/abandon", "post"));
        var reasons = document["components"]!["schemas"]!["Problem"]!["x-aronia-reasons"]!.AsArray();
        Assert.Contains(reasons, r => (string?)r!["reason"] == "idempotencyKeyReused" && ((string?)r["hint"])!.Length > 0);
        var errorProperties = document["components"]!["schemas"]!["Problem"]!["properties"]!["errors"]!["items"]!["properties"]!.AsObject();
        Assert.Equal(new[] { "string", "null" }, errorProperties["detail"]!["type"]!.AsArray().Select(t => (string?)t));
        Assert.Equal(new[] { "string", "null" }, errorProperties["hint"]!["type"]!.AsArray().Select(t => (string?)t));
        // Every $ref resolves inside the document.
        foreach (var reference in Refs(document))
        {
            JsonNode? node = document;
            foreach (var segment in reference.TrimStart('#', '/').Split('/'))
            {
                node = node is JsonObject obj ? obj[segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)] : node is JsonArray array ? array[int.Parse(segment, System.Globalization.CultureInfo.InvariantCulture)] : null;
                Assert.True(node is not null, $"{reference} doesn't resolve");
            }
        }
    }

    [Fact]
    public void Problem_errors_name_a_target_entry_as_a_uuid()
    {
        foreach (var document in new[] { OpenApiDocument.Build(Catalog()), QueryOpenApi.Build() })
        {
            var target = document["components"]!["schemas"]!["Problem"]!["properties"]!["errors"]!["items"]!["properties"]!["target"]!;
            Assert.Equal("string", (string?)target["type"]);
            Assert.Equal("uuid", (string?)target["format"]);
        }
    }

    [Fact]
    public void Request_bodies_leave_the_paths_parameters_out_and_say_when_they_are_required()
    {
        // v1 readiness #10: a body listed its path parameters (required, too), and every body was optional.
        var document = OpenApiDocument.Build(Catalog());
        var schemas = document["components"]!["schemas"]!;
        foreach (var (path, item) in document["paths"]!.AsObject())
        {
            var routes = System.Text.RegularExpressions.Regex.Matches(path, @"\{([A-Za-z0-9_]+)\}").Select(m => m.Groups[1].Value).ToList();
            foreach (var (method, operation) in item!.AsObject())
            {
                if (operation!["requestBody"]?["content"]?["application/json"] is not { } json)
                {
                    continue;
                }
                var body = schemas[((string)json["schema"]!["$ref"]!).Split('/')[^1]]!;
                foreach (var route in routes)
                {
                    Assert.Null(body["properties"]?[route]);
                    Assert.DoesNotContain(route, body["required"]?.AsArray().Select(r => (string?)r) ?? []);
                }
                Assert.Equal(body["required"] is JsonArray { Count: > 0 }, (bool)operation["requestBody"]!["required"]!);
            }
        }
        // entries.publish needs nothing but the path; changesets.create needs its title.
        Assert.False((bool)document["paths"]!["/entries/{entry}/publish"]!["post"]!["requestBody"]!["required"]!);
        Assert.True((bool)document["paths"]!["/changesets"]!["post"]!["requestBody"]!["required"]!);
        // A page size's bounds are the schema's minimum and maximum.
        var limit = schemas["ChangesetsListInput"]!["properties"]!["limit"]!;
        Assert.Equal(1, (int)limit["minimum"]!);
        Assert.Equal(200, (int)limit["maximum"]!);
    }

    [Fact]
    public async Task A_limit_outside_its_bounds_is_refused_rather_than_clamped()
    {
        await using var host = await Hosts.StartAsync();
        var refused = (await host.Authoring.GetJson("tokens?limit=501")).Problem(System.Net.HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/limit", (string?)Assert.Single(refused["errors"]!.AsArray())!["pointer"]);
        (await host.Authoring.GetJson("tokens?limit=0")).Problem(System.Net.HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("tokens?limit=500")).Expect(System.Net.HttpStatusCode.OK);
    }

    private static IEnumerable<string> Refs(JsonNode? node) => node switch
    {
        JsonObject obj => obj.SelectMany(p => p.Key == "$ref" && p.Value is JsonValue v ? [v.GetValue<string>()] : Refs(p.Value)),
        JsonArray array => array.SelectMany(Refs),
        _ => [],
    };
}
