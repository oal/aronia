using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// An entry operation that takes a version, a changeset or field names checks the entry and the actor's site first:
/// a writer limited to another site gets the same not_found/entry for a real entry as for an id that doesn't exist,
/// whether the version exists, the fields are known, or the call is a dry run.
/// </summary>
public sealed class EntryAccessAnswersTests
{
    private const string Writer = "main-writer@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Roles:mainWriter:0"] = "content.read",
                ["Aronia:Access:Roles:mainWriter:1"] = "content.write",
                ["Aronia:Access:Roles:mainWriter:2"] = "content.publish",
                ["Aronia:Access:Roles:mainWriter:3"] = "content.delete",
                ["Aronia:Access:Roles:mainWriter:4"] = "content.visibility",
                [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "mainWriter",
                [$"Aronia:Access:Grants:{Writer}:Site"] = "main",
            });

    private static async Task<(string Entry, string Version, string Parent, string Changeset, string Token)> SeedAsync(AroniaTestHost host)
    {
        var parent = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("hidden", "Hidden", site: "docs"));
        var version = (string)(await host.Authoring.GetJson($"entries/{entry}/versions?kind=published"))
            .Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
        var changeset = await Cs.CreateAsync(host, "An entry elsewhere");
        var token = await host.Services.IssueUserTokenAsync(Writer, "Main writer", ["admin"], Ct);
        return (entry, version, parent, changeset, token);
    }

    private static async Task AssertSameAsync(string what, Func<string, Task<Reply>> call, string entry, string missing)
    {
        var real = await call(entry);
        var unknown = await call(missing);
        Assert.Equal(HttpStatusCode.NotFound, unknown.Status);
        Assert.Equal("not_found", (string?)unknown.Json["code"]);
        Assert.Equal("entry", (string?)unknown.Json["reason"]);
        Assert.True(real.Status == unknown.Status,
            $"{what}: expected {(int)unknown.Status} for the real entry, got {(int)real.Status}: {real.Body?.ToJsonString()}");
        // The trace id differs per request; every other member must be equal once the entry id is the same.
        JsonObject normalized = JsonNode.Parse(real.Body!.ToJsonString().Replace(entry, missing, StringComparison.Ordinal))!.AsObject();
        var expected = unknown.Body!.AsObject();
        normalized.Remove("traceId");
        expected.Remove("traceId");
        Assert.True(JsonNode.DeepEquals(normalized, expected),
            $"{what}: the real entry answered {real.Body.ToJsonString()} and an unknown id {unknown.Body.ToJsonString()}");
    }

    [Fact]
    public async Task Restoring_a_version_answers_a_writer_limited_to_another_site_as_an_unknown_entry_does()
    {
        await using var host = await StartAsync();
        var (entry, version, _, changeset, token) = await SeedAsync(host);
        using var writer = host.CreateAuthoringClient(token);
        var missing = Guid.CreateVersion7().ToString();
        var missingVersion = Guid.CreateVersion7().ToString();
        JsonObject Body() => new() { ["target"] = "shared", ["fields"] = new JsonArray("nope") };

        // A version that isn't the entry's, and a real version with an unknown field, answer alike for either entry.
        await AssertSameAsync("restore with an unknown version", id => writer.PostJson($"entries/{id}/versions/{missingVersion}/restore", Body()), entry, missing);
        await AssertSameAsync("restore with an unknown field", id => writer.PostJson($"entries/{id}/versions/{version}/restore", Body()), entry, missing);
        await AssertSameAsync("restore with an unknown version, dry run", id => writer.PostJson($"entries/{id}/versions/{missingVersion}/restore?dryRun=true", Body()), entry, missing);
        await AssertSameAsync("restore with an unknown field, dry run", id => writer.PostJson($"entries/{id}/versions/{version}/restore?dryRun=true", Body()), entry, missing);
        await AssertSameAsync("restore in a changeset", id => writer.PostJson($"entries/{id}/versions/{version}/restore",
            new JsonObject { ["changeset"] = changeset, ["fields"] = new JsonArray("nope") }), entry, missing);

        // The dry run and the call give the same answer, the trace id aside.
        var real = await writer.PostJson($"entries/{entry}/versions/{version}/restore", Body());
        var dry = await writer.PostJson($"entries/{entry}/versions/{version}/restore?dryRun=true", Body());
        Assert.Equal(real.Status, dry.Status);
        var realBody = real.Body!.AsObject();
        var dryBody = dry.Body!.AsObject();
        realBody.Remove("traceId");
        dryBody.Remove("traceId");
        Assert.True(JsonNode.DeepEquals(realBody, dryBody), $"real {real.Body?.ToJsonString()} vs dry run {dry.Body?.ToJsonString()}");
    }

    [Fact]
    public async Task Entry_operations_that_take_a_version_a_changeset_or_field_names_hide_an_entry_in_another_site()
    {
        await using var host = await StartAsync();
        var (entry, version, parent, changeset, token) = await SeedAsync(host);
        using var writer = host.CreateAuthoringClient(token);
        var missing = Guid.CreateVersion7().ToString();
        var missingVersion = Guid.CreateVersion7().ToString();

        var cases = new (string Name, Func<string, Task<Reply>> Call)[]
        {
            ("entries.get a version", id => writer.GetJson($"entries/{id}@{version}")),
            ("entries.get an unknown version", id => writer.GetJson($"entries/{id}@{missingVersion}")),
            ("entries.get a changeset", id => writer.GetJson($"entries/{id}?changeset={changeset}")),
            ("entries.getVersion", id => writer.GetJson($"entries/{id}/versions/{version}")),
            ("entries.getVersion with an unknown version", id => writer.GetJson($"entries/{id}/versions/{missingVersion}")),
            ("entries.versions", id => writer.GetJson($"entries/{id}/versions")),
            ("entries.versions in a changeset", id => writer.GetJson($"entries/{id}/versions?changeset={changeset}")),
            ("entries.diff a version", id => writer.GetJson($"entries/{id}/diff?from={version}&to=draft")),
            ("entries.diff an unknown version", id => writer.GetJson($"entries/{id}/diff?from={missingVersion}&to=draft")),
            ("entries.diff a changeset", id => writer.GetJson($"entries/{id}/diff?changeset={changeset}")),
            ("entries.events", id => writer.GetJson($"entries/{id}/events")),
            ("entries.whereUsed", id => writer.GetJson($"entries/{id}/references")),
            ("drafts.list", id => writer.GetJson($"entries/{id}/drafts")),
            ("entries.update",
                id => writer.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["nope"] = 1 } })),
            ("entries.update, dry run",
                id => writer.PatchJson($"entries/{id}?dryRun=true", new JsonObject { ["set"] = new JsonObject { ["nope"] = 1 } })),
            ("entries.replacePart",
                id => writer.PutJson($"entries/{id}/parts/en", new JsonObject { ["fields"] = new JsonObject { ["nope"] = 1 }, ["baseRevision"] = 0 })),
            ("entries.replacePart, dry run",
                id => writer.PutJson($"entries/{id}/parts/en?dryRun=true", new JsonObject { ["fields"] = new JsonObject { ["nope"] = 1 }, ["baseRevision"] = 0 })),
            ("entries.addLocale",
                id => writer.PostJson($"entries/{id}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["nope"] = 1 } })),
            ("drafts.checkpoint", id => writer.PostJson($"entries/{id}/checkpoints", new JsonObject { ["target"] = "shared" })),
            ("drafts.discard", id => writer.PostJson($"entries/{id}/drafts/discard", new JsonObject { ["target"] = "shared", ["locale"] = "en" })),
            ("drafts.resolveConflicts",
                id => writer.PostJson($"entries/{id}/conflicts", new JsonObject { ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "nope", ["take"] = "mine" }) })),
            ("drafts.lease", id => writer.PostJson($"entries/{id}/leases", new JsonObject { ["target"] = "shared", ["locale"] = "en" })),
            ("drafts.releaseLease", id => writer.PostJson($"entries/{id}/leases/release", new JsonObject { ["target"] = "shared", ["locale"] = "en" })),
            ("components.extract", id => writer.PostJson($"entries/{id}/components/nope/extract", new JsonObject { ["target"] = "shared" })),
            ("components.inline", id => writer.PostJson($"entries/{id}/components/nope/inline", new JsonObject { ["target"] = "shared" })),
            ("entries.duplicate", id => writer.PostJson($"entries/{id}/duplicate", new JsonObject { ["target"] = "shared" })),
            ("entries.move", id => writer.PostJson($"entries/{id}/move", new JsonObject { ["parent"] = parent, ["changeset"] = changeset })),
            ("entries.setVisibility", id => writer.PostJson($"entries/{id}/visibility", new JsonObject { ["visibility"] = new JsonArray("public"), ["target"] = "shared" })),
            ("entries.publish", id => writer.PostJson($"entries/{id}/publish", new JsonObject())),
            ("entries.unpublish", id => writer.PostJson($"entries/{id}/unpublish", new JsonObject { ["target"] = "shared" })),
            ("entries.delete", id => writer.PostJson($"entries/{id}/delete", new JsonObject { ["target"] = "shared" })),
            ("entries.restore", id => writer.PostJson($"entries/{id}/restore", new JsonObject { ["target"] = "shared" })),
            ("changesets.addEntry", id => writer.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = id })),
            ("changesets.removeEntry", id => writer.PostJson($"changesets/{changeset}/entries/{id}/remove")),
        };
        foreach (var (name, call) in cases)
        {
            await AssertSameAsync(name, call, entry, missing);
        }
    }
}
