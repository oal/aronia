using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A changeset's first write to a part forks it from what the changeset sees (the published version, or the shared draft of a
/// part never published), and a write is compared with that view before anything is forked: the same values change nothing,
/// and a change forks what the fork always took. An author's name and handle are in its invariant part.
/// </summary>
public sealed class ChangesetForkTests
{
    [Fact]
    public async Task A_published_part_is_forked_from_its_published_version_and_not_the_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "Published" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);

        var same = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari", ["handle"] = "Published" })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!);
        Assert.Equal(0, await DraftsAsync(host, changeset));

        // The shared draft's handle is the same as the write's: against the published version it is a change.
        var shared = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)shared["unchanged"]!);
        var renamed = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari N." })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)renamed["unchanged"]!);
        var fields = (await Cs.EntryAsync(host, author, changeset))["fields"]!;
        Assert.Equal("Kari N.", (string?)fields["name"]);
        Assert.Equal("Shared draft", (string?)fields["handle"]);
        Assert.Equal(1, await DraftsAsync(host, changeset));
    }

    [Fact]
    public async Task A_part_never_published_is_forked_from_its_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Per"));
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);

        var same = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Per", ["handle"] = "Shared draft" })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)same["unchanged"]!);
        Assert.Equal(0, await DraftsAsync(host, changeset));

        var renamed = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Per N." })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)renamed["unchanged"]!);
        var fields = (await Cs.EntryAsync(host, author, changeset))["fields"]!;
        Assert.Equal("Per N.", (string?)fields["name"]);
        // The fork took the shared draft's handle along.
        Assert.Equal("Shared draft", (string?)fields["handle"]);
        Assert.Equal(1, await DraftsAsync(host, changeset));
    }

    private static Task<long> DraftsAsync(AroniaTestHost host, string changeset) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(changeset));
}
