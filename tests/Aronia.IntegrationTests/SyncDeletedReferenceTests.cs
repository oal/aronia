using System.Net;
using System.Text.Json.Nodes;
using Aronia.Media.NetVips;
using Aronia.Operations.Tokens;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Sync keeps a reference to an entry deleted here as the source has it (#1021). The check accepts a deleted target only
/// while sync applies a page's steps; publishing judges required references, and ordinary writes still refuse them.
/// </summary>
public sealed class SyncDeletedReferenceTests : IDisposable
{
    private readonly string _sourceBlobs = Directory.CreateTempSubdirectory("aronia-sync-ref-source-").FullName;
    private readonly string _targetBlobs = Directory.CreateTempSubdirectory("aronia-sync-ref-target-").FullName;

    public void Dispose()
    {
        foreach (var folder in new[] { _sourceBlobs, _targetBlobs })
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<AroniaTestHost> SourceAsync(bool listen) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_sourceBlobs).UseNetVips(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" }, listen: listen);

    private async Task<AroniaTestHost> TargetAsync(AroniaTestHost source, bool push)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "development",
        };
        if (push)
        {
            configuration["Aronia:Sync:PushFrom:0"] = "prod";
        }
        else
        {
            var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync to development", Scopes = ["content:read"] })).Secret;
            configuration["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString();
            configuration["Aronia:Sync:Sources:prod:Token"] = token;
        }
        return await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>().UseFileSystemBlobs(_targetBlobs).UseNetVips(), configuration: configuration);
    }

    private static async Task<List<JsonObject>> PullAsync(AroniaTestHost target)
    {
        var steps = new List<JsonObject>();
        for (var i = 0; i < 50; i++)
        {
            var step = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
            steps.Add(step);
            if ((bool?)step["more"] != true)
            {
                return steps;
            }
        }
        throw new InvalidOperationException("sync.pull didn't finish");
    }

    private static async Task WaitForFeedAsync(AroniaTestHost source, Func<IReadOnlyList<SyncItem>, bool> shows, string? since = null)
    {
        await source.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!shows((await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since })).Items))
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the change");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task<string?> CursorAsync(AroniaTestHost target) =>
        (string?)(await target.Authoring.GetJson("sync/sources")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().FirstOrDefault()?["cursor"];

    private static bool Shows(IReadOnlyList<SyncItem> items, string entry, Func<SyncItem, bool>? state = null) =>
        items.LastOrDefault(i => i.Entry == Guid.Parse(entry)) is { } item && (state ?? (i => i.Live))(item);

    private static async Task<(Dictionary<string, string> Reported, string? Last)> BringAsync(AroniaTestHost source, AroniaTestHost target, bool push, string? since)
    {
        if (!push)
        {
            var steps = await PullAsync(target);
            var reported = new Dictionary<string, string>();
            foreach (var conflict in steps.SelectMany(s => s["conflicts"]!.AsArray()))
            {
                reported[(string)conflict!["entry"]!] = (string)conflict["reason"]!;
            }
            return (reported, (string?)steps[^1]["step"]);
        }
        var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since });
        Assert.False(changes.More);
        var results = new List<SyncResult> { await target.ExecuteAsync(new SyncPush { Changes = changes }) };
        do
        {
            results.Add(await target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true }));
        }
        while (results[^1].More);
        var pushed = new Dictionary<string, string>();
        foreach (var conflict in results.SelectMany(r => r.Conflicts))
        {
            pushed[conflict.Entry.ToString()] = conflict.Reason;
        }
        return (pushed, results[^1].Step);
    }

    private static async Task<(Dictionary<string, string> Reported, string? Last)> SyncAsync(AroniaTestHost source, AroniaTestHost target, bool push,
        Func<IReadOnlyList<SyncItem>, bool>? wait = null)
    {
        var since = await CursorAsync(target);
        if (wait is not null)
        {
            await WaitForFeedAsync(source, wait, since);
        }
        else
        {
            await source.WaitForEventsAsync(Ct);
        }
        return await BringAsync(source, target, push, since);
    }

    private static JsonObject? Fields(JsonObject read) => (read["entry"]?["fields"] ?? read["fields"]) as JsonObject;

    private static string? Field(JsonObject read, string key) => (string?)Fields(read)?[key];

    private static JsonObject InternalLink(string target) => JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "the guide", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{target}}" } } } ] } ] } ] }
        """)!.AsObject();

    private static async Task DeleteAsync(HttpClient client, string entry) =>
        (await client.PostJson($"entries/{entry}/delete")).Expect(HttpStatusCode.OK);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_changed_entry_keeps_its_reference_to_a_deleted_entry(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", author));
        var b = await Entries.CreateAndPublishAsync(source, Entries.Article("b", "B", author, parent: root));
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", author, parent: root, extra: new JsonObject { ["related"] = b }));
        await using var target = await TargetAsync(source, push);
        var first = await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, b));
        Assert.Equal("published", first.Last);
        Assert.Empty(first.Reported);

        await DeleteAsync(source.Authoring, b);
        var deleted = await SyncAsync(source, target, push, items => Shows(items, b, i => i.Deleted));
        Assert.Equal("published", deleted.Last);
        Assert.Empty(deleted.Reported);

        (await source.Authoring.PatchJson($"entries/{a}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "A again" } }))
            .Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        var changed = await SyncAsync(source, target, push, items =>
            Shows(items, a, i => (string?)i.Variants?["en"]?["heading"] == "A again"));
        Assert.True(changed.Last == "published", string.Join("; ", changed.Reported));
        Assert.Empty(changed.Reported);

        var read = (await target.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("A again", Field(read, "heading"));
        Assert.Null(Fields(read)?["related"]);
        var authoring = (await target.Authoring.GetJson($"entries/{a}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(b, (string?)Fields(authoring)?["related"]?["id"]);

        var again = await SyncAsync(source, target, push);
        Assert.Equal("upToDate", again.Last);
        Assert.Empty(again.Reported);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_the_target_and_changing_the_referrer_in_one_sync_works(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", author));
        var b = await Entries.CreateAndPublishAsync(source, Entries.Article("b", "B", author, parent: root));
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", author, parent: root, extra: new JsonObject { ["related"] = b }));
        await using var target = await TargetAsync(source, push);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, b))).Last);

        await DeleteAsync(source.Authoring, b);
        (await source.Authoring.PatchJson($"entries/{a}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "A changed" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        var synced = await SyncAsync(source, target, push, items =>
            Shows(items, b, i => i.Deleted) && Shows(items, a, i => (string?)i.Variants?["en"]?["heading"] == "A changed"));
        Assert.True(synced.Last == "published", string.Join("; ", synced.Reported));
        Assert.Empty(synced.Reported);
        Assert.Equal("A changed", Field((await target.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json, "heading"));
        (await target.Authoring.GetJson($"entries/{b}")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restoring_the_deleted_entry_and_changing_the_referrer_in_one_sync_resolves_the_reference(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", author));
        var b = await Entries.CreateAndPublishAsync(source, Entries.Article("b", "B", author, parent: root));
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", author, parent: root, extra: new JsonObject { ["related"] = b }));
        await using var target = await TargetAsync(source, push);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, b))).Last);
        await DeleteAsync(source.Authoring, b);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, b, i => i.Deleted))).Last);

        (await source.Authoring.PostJson($"entries/{b}/restore")).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{b}/publish")).Expect(HttpStatusCode.OK);
        (await source.Authoring.PatchJson($"entries/{a}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "A changed" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        var synced = await SyncAsync(source, target, push, items =>
            Shows(items, b) && Shows(items, a, i => (string?)i.Variants?["en"]?["heading"] == "A changed"));
        Assert.True(synced.Last == "published", string.Join("; ", synced.Reported));
        Assert.Empty(synced.Reported);
        var read = (await target.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("A changed", Field(read, "heading"));
        Assert.Equal(b, (string?)Fields(read)?["related"]?["id"]);
        (await target.Query.GetJson($"entries/{b}?site=docs&locale=en")).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_deleted_only_here_reads_as_null_and_resolves_after_restoring_it(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", author));
        var b = await Entries.CreateAndPublishAsync(source, Entries.Article("b", "B", author, parent: root));
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", author, parent: root, extra: new JsonObject { ["related"] = b }));
        await using var target = await TargetAsync(source, push);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, b))).Last);
        await DeleteAsync(target.Authoring, b);

        (await source.Authoring.PatchJson($"entries/{a}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "A changed" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        var synced = await SyncAsync(source, target, push, items => Shows(items, a, i => (string?)i.Variants?["en"]?["heading"] == "A changed"));
        Assert.True(synced.Last == "published", string.Join("; ", synced.Reported));
        Assert.Empty(synced.Reported);
        var read = (await target.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("A changed", Field(read, "heading"));
        Assert.Null(Fields(read)?["related"]);

        (await target.Authoring.PostJson($"entries/{b}/restore")).Expect(HttpStatusCode.OK);
        (await target.Authoring.PostJson($"entries/{b}/publish")).Expect(HttpStatusCode.OK);
        var after = (await target.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(b, (string?)Fields(after)?["related"]?["id"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_required_reference_to_a_deleted_entry_sets_that_entry_aside_and_publishes_the_rest(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var kari = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var ola = await Entries.CreateAndPublishAsync(source, Entries.Author("Ola"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", kari));
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", kari, parent: root));
        var d = await Entries.CreateAndPublishAsync(source, Entries.Article("d", "D", kari, parent: root));
        await using var target = await TargetAsync(source, push);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, d) && Shows(items, ola))).Last);
        await DeleteAsync(target.Authoring, ola);

        (await source.Authoring.PatchJson($"entries/{a}", new JsonObject
        {
            ["set"] = new JsonObject { ["heading"] = "A changed", ["author"] = ola },
        })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        (await source.Authoring.PatchJson($"entries/{d}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "D changed" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{d}/publish")).Expect(HttpStatusCode.OK);
        var synced = await SyncAsync(source, target, push, items =>
            Shows(items, a, i => (string?)i.Variants?["en"]?["heading"] == "A changed")
            && Shows(items, d, i => (string?)i.Variants?["en"]?["heading"] == "D changed"));
        Assert.True(synced.Last == "published", string.Join("; ", synced.Reported));
        Assert.Equal("invalid", synced.Reported.GetValueOrDefault(a));
        Assert.False(synced.Reported.ContainsKey(d));

        var kept = (await target.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("A", Field(kept, "heading"));
        Assert.Equal(kari, (string?)Fields(kept)?["author"]?["id"]);
        var published = (await target.Query.GetJson($"entries/{d}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("D changed", Field(published, "heading"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task List_link_and_rich_text_link_references_to_a_deleted_entry_are_kept(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", author));
        var b = await Entries.CreateAndPublishAsync(source, Entries.Article("b", "B", author, parent: root));
        var tag = await Entries.CreateAndPublishAsync(source, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", author, parent: root, extra: new JsonObject
        {
            ["tags"] = new JsonArray(tag),
            ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = b },
            ["body"] = InternalLink(b),
        }));
        await using var target = await TargetAsync(source, push);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, b) && Shows(items, tag))).Last);

        await DeleteAsync(source.Authoring, b);
        await DeleteAsync(source.Authoring, tag);
        var gone = await SyncAsync(source, target, push, items => Shows(items, b, i => i.Deleted) && Shows(items, tag, i => i.Deleted));
        Assert.Equal("published", gone.Last);
        Assert.Empty(gone.Reported);

        (await source.Authoring.PatchJson($"entries/{a}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "A changed" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        var synced = await SyncAsync(source, target, push, items => Shows(items, a, i => (string?)i.Variants?["en"]?["heading"] == "A changed"));
        Assert.True(synced.Last == "published", string.Join("; ", synced.Reported));
        Assert.Empty(synced.Reported);

        var read = (await target.Query.GetJson($"entries/{a}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("A changed", Field(read, "heading"));
        var stored = Fields((await target.Authoring.GetJson($"entries/{a}")).Expect(HttpStatusCode.OK).Json)!;
        Assert.Equal(tag, (string?)stored["tags"]![0]!["id"]);
        Assert.Equal(b, (string?)stored["callToAction"]!["ref"]!["id"]);
        Assert.Equal(b, (string?)stored["body"]!["content"]![0]!["content"]![0]!["marks"]![0]!["attrs"]!["ref"]!["id"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ordinary_writes_and_plans_still_refuse_a_deleted_target(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", author));
        var b = await Entries.CreateAndPublishAsync(source, Entries.Article("b", "B", author, parent: root));
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", author, parent: root, extra: new JsonObject { ["related"] = b }));
        await using var target = await TargetAsync(source, push);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, b))).Last);
        await DeleteAsync(source.Authoring, b);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, b, i => i.Deleted))).Last);

        (await target.Authoring.PatchJson($"entries/{a}", new JsonObject { ["set"] = new JsonObject { ["related"] = b } }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Guid.NewGuid().ToString(),
            ["steps"] = new JsonArray(new JsonObject
            {
                ["set"] = new JsonObject { ["id"] = a },
                ["fields"] = new JsonObject { ["related"] = b },
            }),
        };
        (await target.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reviewer_edit_in_an_open_sync_changeset_still_refuses_a_deleted_target(bool push)
    {
        await using var source = await SourceAsync(listen: !push);
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(source, Entries.Article("root", "Root", author));
        var b = await Entries.CreateAndPublishAsync(source, Entries.Article("b", "B", author, parent: root));
        var a = await Entries.CreateAndPublishAsync(source, Entries.Article("a", "A", author, parent: root, extra: new JsonObject { ["related"] = b }));
        var c = await Entries.CreateAndPublishAsync(source, Entries.Article("c", "C", author, parent: root));
        await using var target = await TargetAsync(source, push);
        Assert.Equal("published", (await SyncAsync(source, target, push, items => Shows(items, a) && Shows(items, b) && Shows(items, c))).Last);
        await DeleteAsync(target.Authoring, b);

        (await source.Authoring.PatchJson($"entries/{a}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "A changed" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
        await WaitForFeedAsync(source, items => Shows(items, a, i => (string?)i.Variants?["en"]?["heading"] == "A changed"), await CursorAsync(target));

        Guid pending;
        if (push)
        {
            var changes = await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = await CursorAsync(target) });
            var pushed = await target.ExecuteAsync(new SyncPush { Changes = changes });
            Assert.Equal("pushed", pushed.Step);
            pending = pushed.Changeset!.Value;
        }
        else
        {
            var pulled = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("pulled", (string?)pulled["step"]);
            pending = Guid.Parse((string)pulled["changeset"]!);
        }

        (await target.Authoring.PatchJson($"entries/{c}", new JsonObject
        {
            ["changeset"] = pending,
            ["set"] = new JsonObject { ["related"] = b },
        })).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }
}
