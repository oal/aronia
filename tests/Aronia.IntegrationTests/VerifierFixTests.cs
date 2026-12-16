using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Regression tests for the fixes from the M1-A review. Each fails without its fix.</summary>
public sealed class VerifierFixTests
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

    // 1. Per-field revisions survive publishes and discarded drafts.

    /// <summary>
    /// A changeset that creates a page and a child under it publishes with its dry run's confirm token: what the publish
    /// reads after it starts writing (the parent it just published, with new version ids) isn't part of the state the
    /// token is bound to.
    /// </summary>
    [Fact]
    public async Task A_changeset_creating_a_page_and_its_child_publishes_with_its_dry_runs_confirm_token()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var changeset = await Cs.CreateAsync(host);
        var parent = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("parent", "Parent", site: "main", parent: root).Also(b => b["changeset"] = changeset)))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson("entries", Entries.LandingPage("child", "Child", site: "main", parent: parent).Also(b => b["changeset"] = changeset))).Expect(HttpStatusCode.Created);
        var dry = (await host.Authoring.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token") ?? throw new InvalidOperationException("The dry run returned no confirm token.");
        (await host.Authoring.PostJson($"changesets/{changeset}/publish", null, r => r.Headers.Add("Aronia-Confirm-Token", token))).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson("sites/main/resolve?path=/parent/child")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_stale_patch_after_a_publish_is_a_field_conflict()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "First", 1))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        var problem = (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "Second", 1)))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal("First", (string?)problem["fields"]![0]!["current"]);

        // A stale patch to a field nobody touched still applies.
        (await host.Authoring.PatchJson($"entries/{id}", Set("tagline", "Fine", 1))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_stale_patch_after_the_draft_was_patched_back_to_published_is_a_field_conflict()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Original", site: "main"));
        var start = (long)(await host.Authoring.GetJson($"entries/{id}")).Json["sys"]!["revision"]!;
        var changed = (await host.Authoring.PatchJson($"entries/{id}", Set("heading", "Changed", start))).Expect(HttpStatusCode.OK);
        var seen = (long)changed.Json["entry"]!["sys"]!["revision"]!;
        var back = (await host.Authoring.PatchJson($"entries/{id}", Set("heading", "Original", seen))).Expect(HttpStatusCode.OK);
        Assert.Null(back.Json["draft"]);

        (await host.Authoring.PatchJson($"entries/{id}", Set("heading", "Someone else's", seen)))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
    }

    // 2. An older replica beside a newer applied manifest.

    [Fact]
    public async Task An_older_replica_carries_fields_it_does_not_know_through_its_writes()
    {
        await using var host = await Hosts.StartAsync();
        await ApplyNewerAsync(host, page => page["fields"]!.AsArray().Add(TextField("subtitle")));
        await host.Services.GetRequiredService<Hosting.AroniaInitializer>().InitializeAsync(CancellationToken.None);

        var id = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        // The newer replica published a subtitle, and has a draft change to it.
        await Database.ExecuteAsync(host, """UPDATE aronia.versions SET data = data || '{"subtitle": "Published"}' WHERE entry_id = $1""", Guid.Parse(id));
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.drafts (entry_id, locale, revision, data, changed_fields, bases, updated_by, updated_at)
            SELECT entry_id, '', 1, data || '{"subtitle": "Drafted"}', ARRAY['subtitle'], '{}', '{"kind":"user","id":"other","client":null}', now()
            FROM aronia.versions WHERE entry_id = $1
            """, Guid.Parse(id));

        var patched = (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "From the older replica"))).Expect(HttpStatusCode.OK);
        Assert.False(patched.Json["entry"]!["fields"]!.AsObject().ContainsKey("subtitle"));
        Assert.Contains("subtitle", patched.Json["draft"]!["changedFields"]!.AsArray().Select(f => (string?)f));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.versions WHERE entry_id = $1 AND kind = 'published' AND number > 1 AND data->>'subtitle' = 'Drafted' AND data->>'summary' = 'From the older replica'", Guid.Parse(id)));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND doc->'fields'->>'subtitle' = 'Drafted' AND schema_hash = 'sha256:newer'", Guid.Parse(id)));
        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK);
        Assert.False(resolved.Json["entry"]!["fields"]!.AsObject().ContainsKey("subtitle"));
        Assert.Equal("From the older replica", (string?)resolved.Json["entry"]!["fields"]!["summary"]);
    }

    [Fact]
    public async Task An_older_replica_refuses_to_start_beside_changes_that_are_not_expand_compatible()
    {
        await using var host = await Hosts.StartAsync();
        await ApplyNewerAsync(host, page =>
            page["fields"]!.AsArray().Single(f => (string?)f!["key"] == "heading")!["constraints"]!["maxLength"] = 40);

        var ex = await Assert.ThrowsAsync<Hosting.AroniaStartupException>(() =>
            host.Services.GetRequiredService<Hosting.AroniaInitializer>().InitializeAsync(CancellationToken.None));
        Assert.Contains("landingPage.heading", ex.Message, StringComparison.Ordinal);
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
    }

    // 3. NUL characters.

    [Fact]
    public async Task Nul_characters_are_rejected_as_bad_input()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        // Since the security sweep the executor refuses U+0000 anywhere in an input, before a field sees it (06).
        var text = (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "a\u0000b"))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/set/summary", (string?)text["errors"]![0]!["pointer"]);

        var rich = (await host.Authoring.PatchJson($"entries/{id}", Set("body", JsonNode.Parse("""
            { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "a\u0000b" } ] } ] }
            """)))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal("/set/body/content/0/content/0/text", (string?)rich["errors"]![0]!["pointer"]);
    }

    // 4. Unique violations from concurrent writes are typed conflicts.

    [Fact]
    public async Task Concurrent_creates_with_the_same_id_give_one_entry_and_typed_conflicts()
    {
        await using var host = await Hosts.StartAsync();
        var id = Guid.CreateVersion7();
        var body = new JsonObject { ["type"] = "author", ["id"] = id.ToString(), ["fields"] = new JsonObject { ["name"] = "Kari" } };

        var replies = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => host.Authoring.PostJson("entries", body.DeepClone())));

        Assert.Single(replies, r => r.Status == HttpStatusCode.Created);
        Assert.All(replies.Where(r => r.Status != HttpStatusCode.Created), r => r.Problem(HttpStatusCode.Conflict, "conflict", "entryExists"));
    }

    [Fact]
    public async Task Concurrent_publishes_of_the_same_path_give_one_route_and_typed_conflicts()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var ids = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            ids.Add(await Entries.CreateAsync(host, Entries.LandingPage("same", $"Page {i}", site: "main", parent: root)));
        }

        var replies = await Task.WhenAll(ids.Select(id => host.Authoring.PostJson($"entries/{id}/publish")));

        Assert.Single(replies, r => r.Status == HttpStatusCode.OK);
        Assert.All(replies.Where(r => r.Status != HttpStatusCode.OK), r => r.Problem(HttpStatusCode.Conflict, "conflict", "routeTaken"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.routes WHERE path = '/same'"));
    }

    // 5. Moving a subtree changes the moved documents' ETags and cache tags; resolve's ETag covers its whole body.

    [Fact]
    public async Task Moving_a_subtree_updates_etags_and_tags_the_moved_entries()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var parent = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("guides", "Guides", site: "main", parent: root));
        var child = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("intro", "Intro", site: "main", parent: parent));
        var before = (await host.Query.GetJson("sites/main/resolve?path=/guides/intro")).Expect(HttpStatusCode.OK).Header("ETag");

        (await host.Authoring.PatchJson($"entries/{parent}", Set("slug", "docs"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{parent}/publish")).Expect(HttpStatusCode.OK);

        var after = (await host.Query.GetJson("sites/main/resolve?path=/docs/intro")).Expect(HttpStatusCode.OK).Header("ETag");
        Assert.NotEqual(before, after);
        Assert.Equal(1, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND etag = '\"' || left(encode(sha256(convert_to(doc::text, 'UTF8')), 'hex'), 32) || '\"'",
            "SELECT count(*) FROM published_documents WHERE entry_id = $1 AND etag = '\"' || substr(lower(hex(sha256(doc))), 1, 32) || '\"'"), Guid.Parse(child)));
        Assert.Equal(1, await Database.ScalarAsync(host,
            $"SELECT count(*) FROM aronia.events WHERE type = 'entry.published' AND entry_id = $1 AND payload->'parts'->0->>'number' = {TestDb.Either("'2'", "2")} AND $2 = ANY(cache_tags)", Guid.Parse(parent), $"e:{child}"));
    }

    [Fact]
    public async Task The_resolve_etag_changes_when_a_breadcrumb_changes()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("child", "Child", site: "main", parent: root));
        var before = (await host.Query.GetJson("sites/main/resolve?path=/child")).Expect(HttpStatusCode.OK).Header("ETag");

        (await host.Authoring.PatchJson($"entries/{root}", Set("heading", "Start"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        var reply = (await host.Query.GetJson("sites/main/resolve?path=/child")).Expect(HttpStatusCode.OK);
        Assert.Equal("Start", (string?)reply.Json["breadcrumbs"]![0]!["sys"]!["title"]);
        Assert.NotEqual(before, reply.Header("ETag"));
    }

    // 7. Reads run in one consistent snapshot.

    [Fact]
    public async Task Read_operations_run_in_a_read_only_snapshot()
    {
        var recorder = new RecordingStorage.Counts();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new RecordingStorage(TestDb.StorageOf(sp), recorder));
        });
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var reads = recorder.Reads;

        (await host.Authoring.GetJson($"entries/{id}")).Expect(HttpStatusCode.OK);
        Assert.Equal(reads + 1, recorder.Reads);

        // A read session doesn't see commits made after its first statement.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginReadAsync(CancellationToken.None);
        var first = Assert.Single(await session.Content.GetPartsAsync(Guid.Parse(id), CancellationToken.None));
        (await host.Authoring.PatchJson($"entries/{id}", Set("summary", "Concurrent"))).Expect(HttpStatusCode.OK);
        var second = Assert.Single(await session.Content.GetPartsAsync(Guid.Parse(id), CancellationToken.None));
        var draft = Assert.Single(await session.Content.GetSharedDraftsAsync(Guid.Parse(id), CancellationToken.None));
        Assert.Equal(first.Revision, second.Revision);
        Assert.Equal(first.Revision, draft.Revision);
    }

    // 8. Entry references.

    [Fact]
    public async Task Entry_references_are_described_and_rejected_with_bad_ref()
    {
        await using var host = await Hosts.StartAsync();
        var update = (await host.Authoring.GetJson("operations/entries.update")).Expect(HttpStatusCode.OK).Json;
        var entry = update["input"]!["properties"]!["entry"]!;
        Assert.Equal("string", (string?)entry["type"]);
        Assert.NotNull(entry["pattern"]);
        var parent = (await host.Authoring.GetJson("operations/entries.create")).Json["input"]!["properties"]!["parent"]!;
        Assert.Equal(["string", "null"], parent["type"]!.AsArray().Select(t => (string?)t));

        (await host.Authoring.PatchJson("entries/nope", Set("summary", "x"))).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
        (await host.Authoring.PostJson("entries", Entries.LandingPage("x", site: "main", parent: "not-a-ref"))).Problem(HttpStatusCode.BadRequest, "usage", "badRef");
    }

    // An empty JSON body is no input.

    [Fact]
    public async Task An_empty_json_body_is_treated_as_no_input()
    {
        await using var host = await Hosts.StartAsync();
        var id = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        // As curl sends it: a JSON content type, no Content-Length, no bytes.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"entries/{id}/publish")
        {
            Content = new StringContent("", Encoding.UTF8, "application/json"),
        };
        request.Headers.TransferEncodingChunked = true;
        request.Content.Headers.ContentLength = null;
        var response = await host.Authoring.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static JsonNode TextField(string key) => JsonNode.Parse($$"""
        { "key": "{{key}}", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
        """)!;

    /// <summary>Records a newer manifest (the code's, changed) as revision 2, as a newer replica would have applied it.</summary>
    private static async Task ApplyNewerAsync(AroniaTestHost host, Action<JsonNode> changeLandingPage)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!;
        changeLandingPage(manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "landingPage")!);
        manifest["hash"] = "sha256:newer";
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by)
            VALUES (uuidv7(), 2, 'sha256:newer', $1::jsonb, '{}', now(), '{"kind":"system","id":"system","client":null}')
            """, manifest.ToJsonString());
    }
}

/// <summary>Storage that counts how sessions are opened.</summary>
internal sealed class RecordingStorage(IStorage inner, RecordingStorage.Counts counts) : IStorage
{
    public sealed class Counts
    {
        private int _reads;
        private int _writes;

        public int Reads => _reads;

        public int Writes => _writes;

        public void Read() => Interlocked.Increment(ref _reads);

        public void Write() => Interlocked.Increment(ref _writes);
    }

    public IQueryStore Query => inner.Query;

    public Aronia.Events.IEventLog EventLog => inner.EventLog;

    public ValueTask MigrateAsync(CancellationToken cancellationToken) => inner.MigrateAsync(cancellationToken);

    public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) => inner.IsMigratedAsync(cancellationToken);

    public bool IsDataError(Exception exception) => inner.IsDataError(exception);

    public bool IsTransient(Exception exception) => inner.IsTransient(exception);

    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken)
    {
        counts.Write();
        return inner.BeginAsync(cancellationToken);
    }

    public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken)
    {
        counts.Read();
        return inner.BeginReadAsync(cancellationToken);
    }
}

internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
