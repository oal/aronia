using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>Patches carry the revision the caller last saw, and merge per top-level field.</summary>
public sealed class ConcurrencyTests
{
    private static JsonObject Set(string field, JsonNode? value, long? baseRevision = null)
    {
        var body = new JsonObject { ["set"] = new JsonObject { [field] = value } };
        if (baseRevision is { } revision)
        {
            body["baseRevision"] = revision;
        }
        return body;
    }

    [Fact]
    public async Task A_stale_patch_applies_when_its_fields_did_not_change()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "Kari's summary", 1))).Expect(HttpStatusCode.OK);
        var ola = (await host.Authoring.PatchJson($"entries/{id}", Set("tagline", "Ola's tagline", 1))).Expect(HttpStatusCode.OK);

        Assert.Equal(3, (long)ola.Json["entry"]!["sys"]!["revision"]!);
        Assert.Equal("Kari's summary", (string?)ola.Json["entry"]!["fields"]!["summary"]);
        Assert.Equal("Ola's tagline", (string?)ola.Json["entry"]!["fields"]!["tagline"]);
    }

    [Fact]
    public async Task A_stale_patch_to_a_field_that_changed_is_a_field_conflict()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "First", 1))).Expect(HttpStatusCode.OK);

        var problem = (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "Second", 1)))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");

        var field = Assert.Single(problem["fields"]!.AsArray())!;
        Assert.Equal("summary", (string?)field["field"]);
        Assert.Equal("First", (string?)field["current"]);
        Assert.Equal("Second", (string?)field["yours"]);
        Assert.Equal(2, (long)problem["revision"]!);

        // Sending the value that is already there is never a conflict.
        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "First", 1))).Expect(HttpStatusCode.OK);
        // With the current revision the patch applies.
        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "Second", 2))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_base_revision_from_the_future_is_a_revision_mismatch()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "x", 9))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
    }

    [Fact]
    public async Task If_match_carries_the_base_revision()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var read = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        var etag = read.Header("ETag")!;
        Assert.Equal("\"1\"", etag);

        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "First"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "Second"), r => r.Headers.TryAddWithoutValidation("If-Match", etag)))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
    }

    [Fact]
    public async Task Concurrent_patches_to_different_fields_all_apply()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        var writes = new[] { ("summary", (JsonNode)"s"), ("tagline", "t"), ("readingMinutes", 5), ("featured", true), ("views", 7) }
            .Select(w => host.Authoring.PatchJson($"entries/{id}", Set(w.Item1, w.Item2, 1)));
        var replies = await Task.WhenAll(writes);

        Assert.All(replies, r => r.Expect(HttpStatusCode.OK));
        var entry = (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        Assert.Equal(6, (long)entry.Json["sys"]!["revision"]!);
        Assert.Equal("s", (string?)entry.Json["fields"]!["summary"]);
        Assert.Equal(7, (long)entry.Json["fields"]!["views"]!);
    }
}
