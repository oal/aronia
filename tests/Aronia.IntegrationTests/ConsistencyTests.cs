using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;

using Aronia.Identity;
using Aronia.Statistics;

namespace Aronia.IntegrationTests;

/// <summary>
/// The catalog's consistency tests (docs/spec/11-dx-testing.md): every operation is documented and reachable over
/// HTTP, a dry run returns what the real call returns, and every field kind round-trips.
/// </summary>
public sealed partial class ConsistencyTests
{
    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms
            .AddSite<MainSite>().AddSite<DocsSite>()
            // A blob store, so sync.fetchFiles' case has a file to look at.
            .UseFileSystemBlobs(Directory.CreateTempSubdirectory("aronia-consistency-blobs-").FullName)
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default)
            .AddStatistics()
            // The sign-in pages and the development email sender, so users.invite has somewhere to send people.
            .AddIdentity()
            .WithSmallestBudget());

    // Docs as tests: catalog completeness.

    [Fact]
    public async Task Every_operation_has_a_summary_examples_that_match_its_schema_documented_reasons_and_an_http_projection()
    {
        await using var host = await StartAsync();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        foreach (var operation in catalog.Operations)
        {
            var m = operation.Metadata;
            Assert.True(m.Summary.Length >= 20, $"{operation.Name} needs a summary.");
            Assert.True(operation.Http is not null, $"{operation.Name} has no HTTP projection.");
            Assert.True(m.Examples.Count > 0, $"{operation.Name} needs an example ([OperationExample]).");
            foreach (var example in m.Examples)
            {
                var errors = InputBinding.Validate(catalog.InputSchema(operation), JsonNode.Parse(example.Input));
                Assert.True(errors.Count == 0, $"{operation.Name}'s example '{example.Summary}' doesn't match its input schema: {string.Join("; ", errors.Select(e => e.Pointer + " " + e.Message))}");
            }
            if (m.Effect != Effect.Read || operation.Name.StartsWith("entries.", StringComparison.Ordinal) || operation.Name.StartsWith("changesets.", StringComparison.Ordinal))
            {
                Assert.True(m.Reasons.Count > 0 || operation.Name.StartsWith("schema.", StringComparison.Ordinal), $"{operation.Name} names no reasons ([OperationReasons]).");
            }
            foreach (var reason in m.Reasons)
            {
                Assert.True(ReasonCatalog.Find(reason.Code, reason.Reason) is not null, $"{operation.Name}'s reason {reason} isn't documented.");
            }
            Assert.Equal(m.Effect != Effect.Read, m.DryRunnable);
            Assert.All(m.RequiredPermissions, p => Assert.False(string.IsNullOrWhiteSpace(p)));
        }
    }

    /// <summary>
    /// A pattern in an operation's schema is matched while the request waits, without backtracking and so without a limit on
    /// the clock: one that needs backtracking can't be used there. What it matches doesn't depend on how.
    /// </summary>
    [Fact]
    public async Task Every_pattern_in_the_operations_schemas_is_matched_without_backtracking()
    {
        await using var host = await StartAsync();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var patterns = catalog.Operations.SelectMany(o => new[] { catalog.InputSchema(o), catalog.ResultSchema(o) })
            .SelectMany(s => PatternsIn(JsonNode.Parse(s.GetRawText()))).ToHashSet();
        var id = Guid.NewGuid();
        string[] texts = ["", $"{id}", $"{id}".ToUpperInvariant(), $"{id}\n", $"{id}@{id}", $"{id}@nb", $"{id}:nb-NO", $"{id}:", "/", "/docs/routes", "/a\nb", "main:/docs", "https://example.com/docs", "1:/docs", "docs"];
        Assert.NotEmpty(patterns);
        Assert.All(patterns, p =>
        {
            var pattern = InputBinding.PatternOf(p);
            Assert.True(pattern.Options.HasFlag(RegexOptions.NonBacktracking));
            Assert.Equal(Regex.InfiniteMatchTimeout, pattern.MatchTimeout);
            Assert.All(texts, t => Assert.Equal(Regex.IsMatch(t, p), pattern.IsMatch(t)));
        });

        static IEnumerable<string> PatternsIn(JsonNode? node) => node switch
        {
            JsonObject o => o.SelectMany(p => p is { Key: "pattern", Value: JsonValue v } ? [v.GetValue<string>()] : PatternsIn(p.Value)),
            JsonArray a => a.SelectMany(PatternsIn),
            _ => [],
        };
    }

    [Fact]
    public void Every_typed_reason_is_documented_with_a_description_and_a_hint()
    {
        foreach (var type in ReasonCatalog.Enums)
        {
            foreach (var member in Enum.GetValues(type).Cast<Enum>())
            {
                var reason = ReasonRef.From(member);
                var info = ReasonCatalog.Find(reason.Code, reason.Reason);
                Assert.True(info is not null, $"{reason} has no entry in ReasonCatalog.");
                Assert.True(info.Description.Length > 10 && info.Hint.Length > 10, $"{reason} needs a description and a hint.");
            }
        }
        Assert.Equal(ReasonCatalog.All.Count, ReasonCatalog.All.Select(r => r.ToString()).Distinct().Count());
    }

    // Every operation reachable over HTTP.

    [Fact]
    public async Task Every_operation_answers_over_http_with_a_typed_result_or_a_typed_problem()
    {
        await using var host = await StartAsync();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        foreach (var operation in catalog.Operations)
        {
            var http = operation.Http!;
            var path = RouteParameter().Replace(http.Path, _ => Guid.NewGuid().ToString());
            // An unknown input property is a usage problem from the binder, before anything runs.
            var reply = http.Method == "GET"
                ? await host.Authoring.GetJson($"{path}?notAProperty=1")
                : await host.Authoring.SendJsonAsync(new HttpMethod(http.Method), path, new JsonObject { ["notAProperty"] = 1 });
            reply.Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Contains(reply.Json["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/notAProperty");

            // With a well-formed example input, it runs: a result, or a typed problem (most examples name entries this
            // database doesn't have), never a 500 or an untyped error.
            var example = JsonNode.Parse(operation.Metadata.Examples[0].Input)!.AsObject();
            var examplePath = RouteParameter().Replace(http.Path, m => example[m.Groups[1].Value]?.ToString() ?? Guid.NewGuid().ToString());
            foreach (var name in RouteParameter().Matches(http.Path).Select(m => m.Groups[1].Value))
            {
                example.Remove(name);
            }
            var query = http.Method == "GET" ? "?" + string.Join("&", example.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : p.Value?.ToJsonString() ?? "")}")) : "";
            var dry = operation.Metadata.Effect == Effect.Read ? "" : (query.Length > 1 ? "&" : "?") + "dryRun=true";
            var run = http.Method == "GET"
                ? await host.Authoring.GetJson($"{examplePath}{query}")
                : await host.Authoring.SendJsonAsync(new HttpMethod(http.Method), $"{examplePath}{dry}", example);
            Assert.True((int)run.Status < 500, $"{operation.Name} answered {(int)run.Status}: {run.Body?.ToJsonString()}");
            if ((int)run.Status >= 400)
            {
                Assert.Equal("application/problem+json", run.Response.Content.Headers.ContentType?.MediaType);
                Assert.NotNull((string?)run.Json["reason"]);
                var reason = new ReasonRef((string)run.Json["code"]!, (string)run.Json["reason"]!);
                Assert.True(ReasonCatalog.Find(reason.Code, reason.Reason) is not null, $"{operation.Name} answered with the undocumented reason {reason}.");
            }
        }
    }

    // Dry runs agree with real runs.

    [Fact]
    public async Task For_every_write_a_dry_run_returns_what_the_real_call_returns()
    {
        await using var host = await StartAsync();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        await using var fixtures = await WriteFixtures.CreateAsync(host);
        await using var held = await OneOperationsConnection.HoldAsync(host);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, setup) in fixtures.Cases)
        {
            var operation = catalog.Find(name)!;
            var (path, body) = await setup();
            var url = $"{path}{(path.Contains('?', StringComparison.Ordinal) ? "&" : "?")}dryRun=true";
            var dry = await host.Authoring.SendJsonAsync(new HttpMethod(operation.Http!.Method), url, body?.DeepClone());
            // A call that needs confirming (a move of a published page, M14-A2) is made with its dry run's token.
            var token = dry.Header("Aronia-Confirm-Token");
            var real = await host.Authoring.SendJsonAsync(new HttpMethod(operation.Http!.Method), path, body?.DeepClone(),
                token is null ? null : r => r.Headers.Add("Aronia-Confirm-Token", token));
            Assert.True((int)real.Status < 500, $"{name} answered {(int)real.Status}: {real.Body?.ToJsonString()}");
            Assert.True(dry.Status == real.Status, $"{name}: the dry run answered {(int)dry.Status}, the real call {(int)real.Status}.\n{dry.Body?.ToJsonString()}\n{real.Body?.ToJsonString()}");
            var a = Normalize(dry.Body);
            var b = Normalize(real.Body);
            Assert.True(JsonNode.DeepEquals(a, b), $"{name}: the dry run's result differs from the real call's.\ndry:  {a?.ToJsonString()}\nreal: {b?.ToJsonString()}");
            covered.Add(name);
        }
        var writes = catalog.Operations.Where(o => o.Metadata.Effect != Effect.Read).Select(o => o.Name).ToHashSet();
        Assert.Empty(writes.Except(covered).Order());
    }

    /// <summary>
    /// A response with what legitimately differs between a dry run and a real call made uniform: ids and hashes made
    /// in the call (numbered by first appearance, so equal structure stays equal), secrets, the dryRun flag and trace ids.
    /// </summary>
    private static JsonNode? Normalize(JsonNode? node)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonNode? Walk(JsonNode? n, string? key) => n switch
        {
            JsonObject o => new JsonObject(o.Where(p => p.Key is not ("dryRun" or "traceId")).Select(p => KeyValuePair.Create(p.Key, Walk(p.Value, p.Key)))),
            JsonArray a => new JsonArray([.. a.Select(i => Walk(i, null))]),
            JsonValue v when key == "key" && v.GetValueKind() == System.Text.Json.JsonValueKind.String && ComponentKey().IsMatch(v.GetValue<string>()) => JsonValue.Create("<key>"),
            JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => JsonValue.Create(Name(v.GetValue<string>(), key)),
            _ => n?.DeepClone(),
        };
        string Name(string text, string? key)
        {
            if (Guid.TryParse(text, out var id) && id.Version == 7 || text.StartsWith("sha256:", StringComparison.Ordinal) ||
                Regex.IsMatch(text, "^(ar[usrpc]_|arcs_|svc_|dcr_)") || key is "display" || (key is "detail" && Guid.TryParse(text, out _)))
            {
                if (!names.TryGetValue(text, out var name))
                {
                    names[text] = name = $"<{names.Count}>";
                }
                return name;
            }
            return ComponentKeyInPath().Replace(GuidInText().Replace(text, m => names.TryGetValue(m.Value, out var known) ? known : names[m.Value] = $"<{names.Count}>"), "[k:<key>]");
        }
        return Walk(node, null);
    }

    [GeneratedRegex(@"\{([A-Za-z0-9_]+)\}")]
    private static partial Regex RouteParameter();

    [GeneratedRegex(@"[0-9a-f]{8}-[0-9a-f]{4}-7[0-9a-f]{3}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex GuidInText();

    [GeneratedRegex(@"^[A-Za-z0-9]{4}\z")]
    private static partial Regex ComponentKey();

    [GeneratedRegex(@"\[k:[A-Za-z0-9]{4}\]")]
    private static partial Regex ComponentKeyInPath();

    // Values round-trip, for every field kind.

    private static JsonObject LandingPageWithEveryKind(string image) => new()
    {
        ["slug"] = "every-kind",
        ["heading"] = "Every kind",
        ["summary"] = "Text with an apostrophe's and ümlauts",
        ["tagline"] = "Changed tagline",
        ["body"] = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Bold", "marks": [ { "type": "bold" } ] } ] } ] }"""),
        ["readingMinutes"] = 12,
        ["views"] = 9007199254740991,
        ["rating"] = 4.25,
        ["featured"] = true,
        ["publishedOn"] = "2027-03-01",
        ["opensAt"] = "09:30:15",
        ["eventStart"] = "2027-03-01T10:30:00+01:00",
        ["price"] = "19.90",
        ["status"] = "inReview",
        ["keywords"] = new JsonArray("one", "two"),
        ["scores"] = new JsonArray(3, 7),
        ["history"] = new JsonArray("draft", "published"),
        ["alias"] = "short-name",
        ["location"] = new JsonObject { ["lat"] = 59.9, ["lng"] = 10.75 },
        ["extra"] = new JsonObject { ["any"] = new JsonArray(1, "two", null) },
        ["promos"] = new JsonArray(
            new JsonObject { ["key"] = "p1", ["type"] = "promo", ["fields"] = new JsonObject { ["text"] = "Small" } },
            new JsonObject { ["key"] = "p2", ["type"] = "bigPromo", ["fields"] = new JsonObject { ["text"] = "Big", ["wide"] = true } }),
        ["teaser"] = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Teaser" } ] } ] }"""),
        ["links"] = new JsonArray(
            new JsonObject { ["key"] = "l1", ["fields"] = new JsonObject { ["label"] = "Home", ["target"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/" } } }),
        ["content"] = JsonNode.Parse($$"""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
              { "type": "paragraph", "content": [ { "type": "text", "text": "Read more" } ] },
              { "type": "component", "attrs": { "key": "c1", "componentType": "hero", "fields": { "headline": "Inline", "callToAction": null, "background": "{{image}}" } } } ] }
            """),
    };

    [Fact]
    public async Task Every_field_kind_round_trips_through_get_patch_and_put_without_a_new_version()
    {
        await using var host = await StartAsync();
        // A blob as an upload records it (the bytes don't matter to the round trip).
        var sha = new string('c', 64);
        await Database.ExecuteAsync(host, $"INSERT INTO aronia.blobs (sha256, size, media_type, storage_key, width, height, metadata, created_at) VALUES ('{sha}', 10, 'image/png', 'blobs/x', 4, 3, '{{\"name\": \"dot.png\"}}', now())");
        var image = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["alt"] = "A lighthouse", ["blob"] = new JsonObject { ["sha256"] = sha, ["focalPoint"] = new JsonObject { ["x"] = 0.5, ["y"] = 0.25 } } },
        });
        var (author, root) = await Entries.DocsRootAsync(host);
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = "News" } });
        var shared = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Shared" } });
        var page = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = LandingPageWithEveryKind(image) });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("every", "Every", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Summary",
            ["body"] = JsonNode.Parse($$"""
                { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
                  { "type": "text", "text": "Link", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{author}}" } } } ] } ] } ] }
                """),
            ["tags"] = new JsonArray(tag),
            ["related"] = root,
            ["hero"] = image,
            ["sections"] = new JsonArray(
                new JsonObject { ["key"] = "s1", ["type"] = "hero", ["fields"] = new JsonObject
                {
                    ["headline"] = "Embedded", ["background"] = image,
                    ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = root, ["anchor"] = "top", ["query"] = "a=1" },
                } },
                new JsonObject { ["key"] = "s2", ["type"] = "hero", ["ref"] = shared },
                new JsonObject { ["key"] = "s3", ["type"] = "faq", ["fields"] = new JsonObject { ["items"] = new JsonArray(
                    new JsonObject { ["key"] = "i1", ["type"] = "faqItem", ["fields"] = new JsonObject { ["question"] = "Why?", ["answer"] = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Because." } ] } ] }""") } }) } }),
            ["seo"] = new JsonObject { ["title"] = "Search", ["noIndex"] = true },
            ["social"] = new JsonObject { ["title"] = "Social", ["noIndex"] = false },
            ["feature"] = new JsonObject { ["key"] = "f1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Feature" } },
            ["callToAction"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com/signup" },
        }));

        foreach (var (id, locale, parts) in new[] { (page, (string?)null, new[] { "invariant" }), (article, "en", new[] { "invariant", "en" }), (image, "en", new[] { "invariant", "en" }) })
        {
            var query = locale is null ? "" : $"?locale={locale}";
            var first = (await host.Authoring.GetJson($"entries/{id}{query}")).Expect(HttpStatusCode.OK).Json;
            var versions = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", id);

            // PATCH with everything GET returned.
            var patch = new JsonObject { ["set"] = first["fields"]!.DeepClone(), ["baseRevision"] = first["sys"]!["revision"]!.DeepClone() };
            if (locale is not null)
            {
                patch["locale"] = locale;
            }
            var patched = (await host.Authoring.PatchJson($"entries/{id}", patch)).Expect(HttpStatusCode.OK).Json;
            Assert.True((bool)patched["unchanged"]!, $"PATCH of {id} changed {patched["changes"]?.ToJsonString()}");
            Assert.Empty(patched["changes"]!.AsArray());

            // PUT each part with the part's fields from GET.
            var type = (string)first["type"]!;
            var schema = host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema.FindType(type)!;
            foreach (var part in parts)
            {
                var fields = new JsonObject();
                foreach (var field in schema.Part(part == "invariant").Fields)
                {
                    fields[field.Key] = first["fields"]![field.Key]?.DeepClone();
                }
                var put = (await host.Authoring.SendJsonAsync(HttpMethod.Put, $"entries/{id}/parts/{part}",
                    new JsonObject { ["fields"] = fields, ["baseRevision"] = first["sys"]!["revision"]!.DeepClone() })).Expect(HttpStatusCode.OK).Json;
                Assert.True((bool)put["unchanged"]!, $"PUT of {id}'s {part} part changed {put["changes"]?.ToJsonString()}");
            }

            var second = (await host.Authoring.GetJson($"entries/{id}{query}")).Expect(HttpStatusCode.OK).Json;
            Assert.True(JsonNode.DeepEquals(first, second), $"{first.ToJsonString()}\n{second.ToJsonString()}");
            Assert.Equal("published", (string?)second["sys"]!["status"]);
            Assert.Equal(versions, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid", id));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1::uuid", id));
        }

        // Every kind the model has was covered.
        var kinds = host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema.FindType("landingPage")!.Fields
            .Concat(host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema.FindType("article")!.Fields)
            .Concat(host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema.FindType("image")!.Fields)
            .Select(f => f.Kind).ToHashSet();
        Assert.Equal(Enum.GetValues<Aronia.Schema.FieldKind>().ToHashSet(), kinds);
    }
}
