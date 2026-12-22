using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Plans;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// An input refuses a property it doesn't take at every depth (docs/spec/06-api.md#operation-catalog), not only at its
/// top: a misspelt one left out would do something else than what was asked.
/// </summary>
public sealed class NestedInputTests
{
    private const string Content = "field values: the write checks them against the content model";
    private const string Target = "a plan step's target ({ $key }, { id } or an id): ApplyPlan.Validate refuses what it doesn't take";
    private const string Page = "a page of another environment's feed: a host of a newer version sends what an older one doesn't know, and the push goes on";

    /// <summary>Where an operation's input takes properties its schema doesn't name, and why.</summary>
    private static readonly Dictionary<string, string> Open = new(StringComparer.Ordinal)
    {
        ["drafts.resolveConflicts /resolutions/*/value"] = Content,
        ["entries.addLocale /fields"] = Content,
        ["entries.create /fields"] = Content,
        ["entries.replacePart /fields"] = Content,
        ["entries.update /set"] = Content,
        ["entries.update /ops/*/value"] = Content,
        ["plans.apply /plan/steps/*/fields"] = Content,
        ["plans.apply /plan/steps/*/set"] = Target,
        ["plans.apply /plan/steps/*/move"] = Target,
        ["plans.apply /plan/steps/*/delete"] = Target,
        ["plans.apply /plan/steps/*/unpublish"] = Target,
        ["plans.apply /plan/steps/*/parent"] = Target,
        ["plans.apply /plan/steps/*/after"] = Target,
        ["plans.apply /plan/steps/*/before"] = Target,
        ["sync.push /changes"] = Page,
        ["sync.push /changes/environment"] = Page,
        ["sync.push /changes/items/*"] = Page,
        ["sync.push /changes/items/*/blobs/*"] = Page,
        ["sync.push /changes/items/*/invariant"] = Content,
        ["sync.push /changes/items/*/variants"] = Content,
        ["sync.push /changes/items/*/variants/*"] = Content,
        ["jobs.run /input"] = "a job's input: checked against the job's own schema",
        ["webhooks.create /headers"] = "header names are the caller's",
        ["webhooks.update /headers"] = "header names are the caller's",
        ["webhooks.create /where"] = "a filter over fields: checked against the content model, as the Query API's where",
        ["webhooks.update /where"] = "a filter over fields: checked against the content model, as the Query API's where",
    };

    [Fact]
    public void Every_nested_object_of_an_input_refuses_unknown_properties_or_has_a_reason_not_to()
    {
        var catalog = new OperationCatalog(CoreOperations.Descriptors);
        var open = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var operation in catalog.Operations)
        {
            var schema = catalog.InputSchema(operation);
            Walk(schema, schema, operation.Name + " ", []);
        }

        Assert.True(open.Except(Open.Keys).Order(StringComparer.Ordinal).ToList() is { Count: 0 } unlisted,
            $"These accept properties they don't know: put [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)] on the type, or list them here with the reason.\n{string.Join("\n", open.Except(Open.Keys))}");
        Assert.True(Open.Keys.Except(open).ToList() is { Count: 0 }, $"These are listed and refuse unknown properties, or are gone: {string.Join(", ", Open.Keys.Except(open))}");

        void Walk(JsonElement root, JsonElement schema, string path, IReadOnlyList<string> followed)
        {
            if (schema.ValueKind != JsonValueKind.Object)
            {
                // true: any JSON.
                open.Add(path);
                return;
            }
            if (schema.TryGetProperty("$ref", out var reference))
            {
                var pointer = reference.GetString()!;
                if (!followed.Contains(pointer))
                {
                    var target = pointer.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries)
                        .Aggregate(root, (at, segment) => at.ValueKind == JsonValueKind.Array ? at[int.Parse(segment, System.Globalization.CultureInfo.InvariantCulture)] : at.GetProperty(segment));
                    Walk(root, target, path, [.. followed, pointer]);
                }
                return;
            }
            string[] composed = ["anyOf", "oneOf", "allOf"];
            foreach (var option in composed.Where(k => schema.TryGetProperty(k, out _)).SelectMany(k => schema.GetProperty(k).EnumerateArray()))
            {
                Walk(root, option, path, followed);
            }
            var typed = schema.TryGetProperty("type", out var type);
            if (!typed)
            {
                if (!schema.TryGetProperty("enum", out _) && !composed.Any(k => schema.TryGetProperty(k, out _)))
                {
                    open.Add(path);
                }
                return;
            }
            var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(t => t.GetString()).ToList() : [type.GetString()];
            if (types.Contains("object"))
            {
                var closed = schema.TryGetProperty("additionalProperties", out var additional) && additional.ValueKind == JsonValueKind.False;
                if (!closed)
                {
                    open.Add(path);
                    if (additional.ValueKind == JsonValueKind.Object)
                    {
                        Walk(root, additional, path + "/*", followed);
                    }
                }
                foreach (var property in schema.TryGetProperty("properties", out var properties) ? properties.EnumerateObject() : default)
                {
                    Walk(root, property.Value, $"{path}/{property.Name}", followed);
                }
            }
            if (types.Contains("array"))
            {
                if (schema.TryGetProperty("items", out var items))
                {
                    Walk(root, items, path + "/*", followed);
                }
                else
                {
                    open.Add(path);
                }
            }
        }
    }

    [Theory]
    [InlineData("entries.update", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "ops": [ { "op": "move", "path": "sections", "key": "b", "befor": "a" } ] }""",
        "/ops/0/befor", "'befor' isn't a property here (properties: op, path, key, after, before, value)")]
    [InlineData("drafts.resolveConflicts", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "resolutions": [ { "field": "heading", "take": "mine", "locale": "nb" } ] }""",
        "/resolutions/0/locale", "'locale' isn't a property here (properties: field, take, value)")]
    [InlineData("plans.apply", """{ "plan": { "steps": [], "published": true } }""",
        "/plan/published", "'published' isn't a property here (properties: version, namespace, changeset, steps, publish)")]
    [InlineData("plans.apply", """{ "plan": { "steps": [], "changeset": { "title": "Seed", "name": "seed" } } }""",
        "/plan/changeset/name", "'name' isn't a property here (properties: title, description, id)")]
    [InlineData("plans.apply", """{ "plan": { "steps": [ { "create": "author", "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "field": { "name": "Kari" } } ] } }""",
        "/plan/steps/0/field", "'field' isn't a property here (properties: create, set, move, delete, unpublish, key, id, site, parent, after, before, locale, fields, mode, visibility, publishedAt)")]
    [InlineData("plans.apply", """{ "plan": { "steps": [ { "unpublish": { "id": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "locale": "nb" } } ] } }""",
        "/plan/steps/0/unpublish/locale", "'locale' isn't a property of step 0's unpublish (properties: $key, id); locale goes beside unpublish, in the step")]
    [InlineData("plans.apply", """{ "plan": { "steps": [ { "move": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "parent": { "path": "/news", "site": "docs" } } ] } }""",
        "/plan/steps/0/parent/site", "'site' isn't a property of step 0's parent (properties: $key, id, path, locale)")]
    public async Task An_unknown_property_in_a_nested_object_is_refused_with_its_name_and_the_ones_it_takes(string operation, string input, string pointer, string message)
    {
        await using var host = await Hosts.StartAsync();
        var http = host.Services.GetRequiredService<OperationCatalog>().Find(operation)!.Http!;
        var body = JsonNode.Parse(input)!.AsObject();
        var path = http.Path;
        if ((string?)body["entry"] is { } entry)
        {
            path = path.Replace("{entry}", entry, StringComparison.Ordinal);
            body.Remove("entry");
        }
        var problem = (await host.Authoring.SendJsonAsync(new HttpMethod(http.Method), path, body)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var error = Assert.Single(problem["errors"]!.AsArray())!;
        Assert.Equal((pointer, message), ((string?)error["pointer"], (string?)error["message"]));
        Assert.Contains(message, (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_push_from_a_newer_host_with_properties_this_one_does_not_know_is_applied()
    {
        await using var source = await Hosts.StartAsync();
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var changes = await source.ExecuteAsync(new GetSyncChanges());
        while (!changes.Items.Any(i => i.Entry == Guid.Parse(kari) && i.Live))
        {
            // The feed trails the commit.
            await Task.Delay(50, TestContext.Current.CancellationToken);
            changes = await source.ExecuteAsync(new GetSyncChanges());
        }

        var page = JsonSerializer.SerializeToNode(changes, AroniaJson.Context.SyncChanges)!.AsObject();
        page["addedLater"] = 1;
        page["environment"]!["addedLater"] = 1;
        page["items"]![0]!["addedLater"] = 1;
        await using var target = await Hosts.StartAsync();
        var pushed = (await target.Authoring.PostJson("sync/push", new JsonObject { ["changes"] = page })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("pushed", (string?)pushed["step"]);
        Assert.Contains(pushed["applied"]!.AsArray(), a => (string?)a!["entry"] == kari);
    }

    [Fact]
    public async Task A_run_queued_by_a_newer_host_is_read_without_the_properties_this_one_does_not_know()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:DryRunStepLimit"] = "1" });
        var plan = JsonNode.Parse("""{ "version": 1, "changeset": { "title": "Many" }, "steps": [ { "create": "author", "fields": { "name": "Kari" } }, { "create": "author", "fields": { "name": "Ola" } } ] }""");
        var started = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Expect(HttpStatusCode.Accepted).Json;
        var id = Guid.Parse((string)started["run"]!["id"]!);
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(TestContext.Current.CancellationToken))
        {
            var run = (await session.Operations.LockRunAsync(id, TestContext.Current.CancellationToken))!;
            var input = (JsonObject)run.Input.DeepClone();
            input["plan"]!["addedLater"] = null;
            input["plan"]!["changeset"]!["addedLater"] = null;
            foreach (var step in input["plan"]!["steps"]!.AsArray())
            {
                step!["addedLater"] = null;
            }
            var read = PlanRuns.Stored(run with { Input = input });
            Assert.Equal(["Kari", "Ola"], read.Steps.Select(s => (string?)s.Fields!["name"]));
            Assert.Equal("Many", read.Changeset!.Title);
        }
    }
}
