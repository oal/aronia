using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A <c>baseRevision</c> read in another view than the one written (the shared draft's, for a write into a changeset) is
/// refused, and the problem's fix works when it is followed as it is: it reads the entry where the write goes.
/// </summary>
public sealed class BaseRevisionTests
{
    /// <summary>An author in the shared draft at a revision its view in the changeset hasn't reached.</summary>
    private static async Task<(string Author, long Shared)> AuthorAsync(AroniaTestHost host, string state, string changeset)
    {
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        if (state != "never published")
        {
            (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        }
        if (state == "drafted in the changeset")
        {
            (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari in the changeset" })).Expect(HttpStatusCode.OK);
        }
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "shared" })).Expect(HttpStatusCode.OK);
        return (author, await RevisionAsync(host, author));
    }

    private static async Task<long> RevisionAsync(AroniaTestHost host, string entry, string? changeset = null) =>
        (long)(await Cs.EntryAsync(host, entry, changeset))["sys"]!["revision"]!;

    /// <summary>Runs a problem's fix, a read of the entry, exactly as given.</summary>
    private static async Task<JsonObject> FollowAsync(HttpClient client, JsonObject problem)
    {
        var fix = problem["fix"]!;
        Assert.Equal("entries.get", (string?)fix["operation"]);
        var input = fix["input"]!.AsObject();
        var query = string.Join("&", input.Where(p => p.Key != "entry").Select(p => $"{p.Key}={p.Value}"));
        return (await client.GetJson($"entries/{input["entry"]}?{query}")).Expect(HttpStatusCode.OK).Json;
    }

    [Theory]
    [InlineData("never published")]
    [InlineData("published")]
    [InlineData("drafted in the changeset")]
    public async Task A_revision_of_the_shared_draft_is_refused_in_a_changeset_with_a_fix_that_reads_it_there(string state)
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var (author, shared) = await AuthorAsync(host, state, changeset);
        Assert.True(await RevisionAsync(host, author, changeset) < shared);
        var version = (string)(await host.Authoring.PostJson($"entries/{author}/checkpoints", new JsonObject())).Json["versions"]![0]!["id"]!;

        // Each operation that takes the revision, sent the shared draft's first and then the one its fix read.
        var writes = new (string Name, Func<long, Task<Reply>> Send)[]
        {
            ("update", revision => host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N." }, ["changeset"] = changeset, ["baseRevision"] = revision })),
            ("restoreVersion", revision => host.Authoring.PostJson($"entries/{author}/versions/{version}/restore", new JsonObject { ["changeset"] = changeset, ["baseRevision"] = revision })),
            ("replacePart", revision => host.Authoring.PutJson($"entries/{author}/parts/invariant", new JsonObject { ["fields"] = new JsonObject { ["name"] = "Kari Nordmann" }, ["changeset"] = changeset, ["baseRevision"] = revision })),
        };
        foreach (var (name, send) in writes)
        {
            // Newer than what the changeset has, whatever the writes before made of it.
            (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "shared by " + name })).Expect(HttpStatusCode.OK);
            var problem = (await send(await RevisionAsync(host, author))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
            Assert.Contains(changeset, (string?)problem["detail"], StringComparison.Ordinal);
            Assert.Contains($"changeset {changeset}", (string?)problem["hint"], StringComparison.Ordinal);
            var read = await FollowAsync(host.Authoring, problem);
            (await send((long)read["sys"]!["revision"]!)).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_refusal_says_that_a_part_never_published_is_forked_from_the_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var (author, shared) = await AuthorAsync(host, "never published", changeset);
        Task<Reply> Send(string entry, long revision) => host.Authoring.PatchJson($"entries/{entry}",
            new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari N." }, ["changeset"] = changeset, ["baseRevision"] = revision });
        var problem = (await Send(author, shared)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("was never published", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Contains("takes the shared draft's values for the fields it doesn't set", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("shows what is published", (string?)problem["hint"], StringComparison.Ordinal);

        // A full replace gives every field, so it takes nothing from the shared draft and isn't told that it does.
        var replaced = (await host.Authoring.PutJson($"entries/{author}/parts/invariant",
            new JsonObject { ["fields"] = new JsonObject { ["name"] = "Kari N." }, ["changeset"] = changeset, ["baseRevision"] = shared })).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("was never published", (string?)replaced["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("takes the shared draft's values", (string?)replaced["hint"], StringComparison.Ordinal);

        // As the hint says: the read doesn't show the handle, which only the shared draft has, and the write brings it along.
        var read = await FollowAsync(host.Authoring, problem);
        Assert.Equal(0, (long)read["sys"]!["revision"]!);
        Assert.Null(read["fields"]!["handle"]);
        (await Send(author, 0)).Expect(HttpStatusCode.OK);
        var fields = (await Cs.EntryAsync(host, author, changeset))["fields"]!;
        Assert.Equal("Kari N.", (string?)fields["name"]);
        Assert.Equal("shared", (string?)fields["handle"]);

        // One unpublished since shows what it was last published as, and is forked from the shared draft too.
        var (down, _) = await AuthorAsync(host, "published", changeset);
        (await host.Authoring.PostConfirmed($"entries/{down}/unpublish", new JsonObject())).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, down, null, new JsonObject { ["handle"] = "shared after" })).Expect(HttpStatusCode.OK);
        var unpublished = (await Send(down, await RevisionAsync(host, down))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("as it was last published", (string?)unpublished["hint"], StringComparison.Ordinal);
        read = await FollowAsync(host.Authoring, unpublished);
        Assert.Null(read["fields"]!["handle"]);
        (await Send(down, (long)read["sys"]!["revision"]!)).Expect(HttpStatusCode.OK);
        Assert.Equal("shared after", (string?)(await Cs.EntryAsync(host, down, changeset))["fields"]!["handle"]);

        // A published one is forked from what is published, and the refusal says that instead.
        var (published, revision) = await AuthorAsync(host, "published", changeset);
        var other = (await Send(published, revision)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("shows what is published", (string?)other["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("never published", (string?)other["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_write_to_the_shared_draft_with_a_changesets_revision_is_told_to_read_the_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari N." })).Expect(HttpStatusCode.OK);

        Task<Reply> Send(long revision) => host.Authoring.PatchJson($"entries/{author}",
            new JsonObject { ["set"] = new JsonObject { ["handle"] = "kari" }, ["target"] = "shared", ["baseRevision"] = revision });
        var problem = (await Send(await RevisionAsync(host, author, changeset))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("without a changeset", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.False(problem["fix"]!["input"]!.AsObject().ContainsKey("changeset"));
        var read = await FollowAsync(host.Authoring, problem);
        (await Send((long)read["sys"]!["revision"]!)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_field_conflict_in_a_changeset_is_read_there_too()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        var shared = await RevisionAsync(host, author);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari N." })).Expect(HttpStatusCode.OK);

        Task<Reply> Send(long revision) => host.Authoring.PatchJson($"entries/{author}",
            new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari Nordmann" }, ["changeset"] = changeset, ["baseRevision"] = revision });
        // Reading the shared draft again would give the same revision, and the same conflict.
        var read = await FollowAsync(host.Authoring, (await Send(shared)).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict"));
        Assert.Equal("Kari N.", (string?)read["fields"]!["name"]);
        (await Send((long)read["sys"]!["revision"]!)).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// A published author drafted in a view (null: the shared draft), whose name was written there before another view's
    /// revision, returned, and whose handle after it: the number is no newer than the view's, and the name hasn't changed since.
    /// </summary>
    private static async Task<(string Author, long Other)> OverlappingAsync(AroniaTestHost host, string? view, string? other)
    {
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "here" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, view, new JsonObject { ["name"] = "Kari here", ["handle"] = "first" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, other, new JsonObject { ["handle"] = "elsewhere" })).Expect(HttpStatusCode.OK);
        var revision = await RevisionAsync(host, author, other);
        (await Cs.PatchAsync(host, author, view, new JsonObject { ["handle"] = "here" })).Expect(HttpStatusCode.OK);
        Assert.True(await RevisionAsync(host, author, view) > revision);
        return (author, revision);
    }

    private static Task<Reply> NameAsync(AroniaTestHost host, string author, string? view, long revision, string name = "Kari N.")
    {
        var body = new JsonObject { ["set"] = new JsonObject { ["name"] = name }, ["baseRevision"] = revision };
        body[view is null ? "target" : "changeset"] = view ?? "shared";
        return host.Authoring.PatchJson($"entries/{author}", body);
    }

    [Theory]
    [InlineData("shared", "changeset")]
    [InlineData("changeset", "shared")]
    [InlineData("changeset", "another changeset")]
    [InlineData("changeset", "a closed changeset")]
    public async Task A_revision_written_in_another_layer_is_refused_though_it_is_no_newer_than_the_views(string written, string read)
    {
        await using var host = await Hosts.StartAsync();
        var view = written == "shared" ? null : await Cs.CreateAsync(host);
        var other = read == "shared" ? null : await Cs.CreateAsync(host, "Another");
        var (author, revision) = await OverlappingAsync(host, view, other);
        if (read == "a closed changeset")
        {
            (await host.Authoring.PostConfirmed($"changesets/{other}/abandon", new JsonObject())).Expect(HttpStatusCode.OK);
        }

        var problem = (await NameAsync(host, author, view, revision)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("was read in another view", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains(view ?? "the shared draft", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal("Kari here", (string?)(await Cs.EntryAsync(host, author, view))["fields"]!["name"]);

        // Sent as it is there, it changes nothing: never a conflict.
        Assert.True((bool)(await NameAsync(host, author, view, revision, "Kari here")).Expect(HttpStatusCode.OK).Json["unchanged"]!);

        // A restore is a patch too (this one changes the name alone).
        var version = (string)(await host.Authoring.GetJson($"entries/{author}/versions?locale=invariant&kind=published")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
        var restore = new JsonObject { ["baseRevision"] = revision, [view is null ? "target" : "changeset"] = view ?? "shared" };
        (await host.Authoring.PostJson($"entries/{author}/versions/{version}/restore", restore)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");

        var there = await FollowAsync(host.Authoring, problem);
        (await NameAsync(host, author, view, (long)there["sys"]!["revision"]!)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_older_revision_of_the_same_view_and_a_publishs_are_taken()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        // Read in the changeset without a draft there: what is published. Others then write the handle in every view.
        var published = await RevisionAsync(host, author, changeset);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["handle"] = "changeset" })).Expect(HttpStatusCode.OK);
        var drafted = await RevisionAsync(host, author, changeset);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "shared" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["handle"] = "again" })).Expect(HttpStatusCode.OK);

        (await NameAsync(host, author, changeset, published, "Kari 1")).Expect(HttpStatusCode.OK);
        (await NameAsync(host, author, null, published, "Kari 2")).Expect(HttpStatusCode.OK);
        // And the changeset's own, once the entry's draft there was discarded and made again.
        (await host.Authoring.PostJson($"entries/{author}/drafts/discard", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["handle"] = "once more" })).Expect(HttpStatusCode.OK);
        (await NameAsync(host, author, changeset, drafted, "Kari 3")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Moving_a_shared_draft_into_a_changeset_gives_each_a_revision_of_its_own()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);

        async Task<(string Changeset, long Shared, long Moved)> MoveAsync(string handle)
        {
            var changeset = await Cs.CreateAsync(host);
            (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = handle })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = author, ["move"] = true })).Expect(HttpStatusCode.OK);
            return (changeset, await RevisionAsync(host, author), await RevisionAsync(host, author, changeset));
        }
        async Task LaterAsync(string changeset)
        {
            (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "shared later" })).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["handle"] = "changeset later" })).Expect(HttpStatusCode.OK);
        }

        var (first, shared, moved) = await MoveAsync("first");
        Assert.NotEqual(shared, moved);
        await LaterAsync(first);
        (await NameAsync(host, author, null, moved)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        (await NameAsync(host, author, first, shared)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        (await NameAsync(host, author, null, shared, "Kari 1")).Expect(HttpStatusCode.OK);
        (await NameAsync(host, author, first, moved, "Kari 2")).Expect(HttpStatusCode.OK);

        // As an earlier version wrote it: one revision for both, which the changeset's event didn't name. It is both views'.
        (var second, shared, moved) = await MoveAsync("second");
        await Database.ExecuteAsync(host, "UPDATE aronia.events SET payload = jsonb_set(payload, '{revision}', to_jsonb($2::bigint)) WHERE entry_id = $1 AND type = 'entry.draftSaved' AND (payload ->> 'revision')::bigint = $3",
            Guid.Parse(author), moved, shared);
        await Database.ExecuteAsync(host, "UPDATE aronia.events SET payload = payload - 'revision' WHERE entry_id = $1 AND type = 'changeset.entryAdded' AND changeset_id = $2",
            Guid.Parse(author), Guid.Parse(second));
        await LaterAsync(second);
        (await NameAsync(host, author, second, moved, "Kari 3")).Expect(HttpStatusCode.OK);
        (await NameAsync(host, author, null, moved, "Kari 4")).Expect(HttpStatusCode.OK);
        (await NameAsync(host, author, first, moved, "Kari 5")).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
    }

    [Fact]
    public async Task A_revision_whose_event_retention_removed_is_checked_as_before()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var (author, revision) = await OverlappingAsync(host, changeset, null);
        (await NameAsync(host, author, changeset, revision)).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        await Database.ExecuteAsync(host, "DELETE FROM aronia.events WHERE entry_id = $1 AND retention = 'draft'", Guid.Parse(author));
        (await NameAsync(host, author, changeset, revision)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Resolving_conflicts_with_a_revision_of_another_view_names_the_one_to_read()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari in the changeset" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["name"] = "Kari published" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "shared" })).Expect(HttpStatusCode.OK);

        Task<Reply> Send(long revision) => host.Authoring.PostJson($"entries/{author}/conflicts", new JsonObject
        {
            ["changeset"] = changeset, ["baseRevision"] = revision, ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "name", ["take"] = "mine" }),
        });
        var read = await FollowAsync(host.Authoring, (await Send(await RevisionAsync(host, author))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch"));
        (await Send((long)read["sys"]!["revision"]!)).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_agents_first_write_is_never_told_to_read_a_changeset_that_was_rolled_back(bool dryRun)
    {
        await using var host = await Hosts.StartAsync();
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        JsonObject Body(long revision) => new() { ["set"] = new JsonObject { ["name"] = "Kari N." }, ["baseRevision"] = revision };

        // The refusal rolled back the changeset the write opened, so there is nothing to read in it.
        var shared = (long)(await agent.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json["sys"]!["revision"]!;
        var problem = (await agent.PatchJson($"entries/{author}{(dryRun ? "?dryRun=true" : "")}", Body(shared))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Empty((await host.Authoring.GetJson("changesets?kind=agent")).Json["items"]!.AsArray());
        Assert.Contains("in a new changeset of your own", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.DoesNotMatch("[0-9a-f]{8}-[0-9a-f]{4}-", (string)problem["detail"]!);
        Assert.Contains("use one you already created", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Contains("in every later write", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Equal("changesets.create", (string?)problem["fix"]!["operation"]);
        var created = (string)(await agent.PostJson("changesets", problem["fix"]!["input"]!.DeepClone().AsObject())).Expect(HttpStatusCode.Created).Json["id"]!;
        var read = (await agent.GetJson($"entries/{author}?changeset={created}")).Expect(HttpStatusCode.OK).Json;
        var body = Body((long)read["sys"]!["revision"]!);
        body["changeset"] = created;
        (await agent.PatchJson($"entries/{author}", body)).Expect(HttpStatusCode.OK);

        // The work's next entry is told the same, and goes into the changeset it created: no second one opens.
        var second = await Entries.CreateAsync(host, Entries.Author("Per"));
        var next = (await agent.PatchJson($"entries/{second}", Body(await RevisionAsync(host, second)))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("use one you already created", (string?)next["hint"], StringComparison.Ordinal);
        body = Body((long)(await agent.GetJson($"entries/{second}?changeset={created}")).Expect(HttpStatusCode.OK).Json["sys"]!["revision"]!);
        body["changeset"] = created;
        (await agent.PatchJson($"entries/{second}", body)).Expect(HttpStatusCode.OK);
        Assert.Equal(created, (string?)Assert.Single((await host.Authoring.GetJson("changesets")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!["id"]);

        // With its own changeset open, an untargeted write names it.
        (await agent.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["handle"] = "kari" } })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "shared" })).Expect(HttpStatusCode.OK);
        var again = await FollowAsync(agent, (await agent.PatchJson($"entries/{author}", Body(await RevisionAsync(host, author)))).Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch"));
        (await agent.PatchJson($"entries/{author}", Body((long)again["sys"]!["revision"]!))).Expect(HttpStatusCode.OK);
    }
}
