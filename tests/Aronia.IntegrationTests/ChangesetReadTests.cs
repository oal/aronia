using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// A changeset's drafts are read with only the fields they change. Its content hash, which approvals are given for, is the same as from the whole drafts.
/// </summary>
public sealed class ChangesetReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_changesets_drafts_have_only_what_it_changes_and_the_same_content_hash()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("landing", "Landing", "main", extra: new JsonObject
        {
            ["summary"] = "Never changed here", ["tagline"] = "Cleared here", ["price"] = 12.50m,
        }));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Author"));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, changeset, new JsonObject
        {
            ["heading"] = "Blåbær \"og\" <b>&amp;</b> \u2028 \ud83c\udf53 \\ /",
            ["price"] = 1234567890.10m,
            ["rating"] = 1.5e-7,
            ["extra"] = new JsonObject { ["zebra"] = 1.0, ["a.b"] = new JsonArray(1, null, "två", new JsonObject()), ["b\"c"] = true, [""] = "é" },
            ["body"] = JsonNode.Parse("""{ "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "Tëxt" } ] } ] }"""),
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["changeset"] = changeset, ["unset"] = new JsonArray("tagline") })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Changed" })).Expect(HttpStatusCode.OK);

        var id = Guid.Parse(changeset);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        var read = await session.Content.GetChangesetDraftsAsync(id, Ct);
        var several = await session.Content.GetChangesetDraftsAsync([id], Ct);
        var whole = new List<DraftRow>();
        foreach (var entry in read.Select(d => d.EntryId).Distinct())
        {
            whole.AddRange((await session.Content.GetDraftsAsync(entry, Ct)).Where(d => d.ChangesetId == id));
        }

        Assert.Equal(whole.Count, read.Count);
        Assert.Contains(whole, d => d.Data.ContainsKey("summary"));
        foreach (var (draft, other) in read.Zip(several))
        {
            var full = whole.Single(d => d.EntryId == draft.EntryId && d.Locale == draft.Locale);
            Assert.Equal(full.ChangedFields, draft.ChangedFields);
            Assert.Equal(full.Data.Select(p => p.Key).Where(full.ChangedFields.Contains).Order(), draft.Data.Select(p => p.Key).Order());
            Assert.All(full.ChangedFields, f => Assert.Equal(full.Data[f]?.ToJsonString(), draft.Data[f]?.ToJsonString()));
            Assert.Equal(draft.Data.ToJsonString(), other.Data.ToJsonString());
        }
        Assert.Equal(ChangesetRules.ContentHash(whole, [], []), ChangesetRules.ContentHash(read, [], []));
        Assert.Equal(ChangesetRules.ContentHash(whole, [], []), ChangesetRules.ContentHash(several, [], []));
    }
}
