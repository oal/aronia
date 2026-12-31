using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary><c>entries.getMany</c>: what <c>entries.get</c> returns in each locale of many entries, but for what references say of their targets.</summary>
public sealed class GetEntriesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<EntryReads> ReadAsync(AroniaTestHost host, params IEnumerable<Guid> ids) =>
        host.Executor.ExecuteAsync(new GetEntries { Entries = [.. ids] }, new ExecutionOptions(host.Actor), Ct);

    /// <summary>A read as both operations should give it: references by their ids, and without what only <c>entries.get</c> says.</summary>
    private static string Comparable(AroniaTestHost host, EntryView view)
    {
        var schema = host.Services.GetRequiredService<SchemaRegistry>().Schema;
        var fields = (JsonObject)view.Fields.DeepClone();
        ReferenceExpander.Collapse(schema, schema.FindType(view.Type)!, fields);
        return JsonSerializer.Serialize(view with { Fields = fields, Sys = view.Sys with { Leases = null, Conflicts = null, Rights = null } }, AroniaJsonContext.Default.EntryView);
    }

    private static JsonObject Rich(string link) => (JsonObject)JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [
          { "type": "text", "text": "link", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{link}}" } } } ] } ] } ] }
        """)!;

    [Fact]
    public async Task Each_entry_comes_in_every_locale_it_has_as_entries_get_reads_it()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
        var hero = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Shared" } });
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject
        {
            ["body"] = Rich(author),
            ["sections"] = new JsonArray(
                new JsonObject { ["type"] = "hero", ["ref"] = hero },
                new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Own", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = author } } }),
        }));
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem", ["body"] = Rich(author) },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        // A drafted change, a page never published, one written in nb alone, and one without localized fields.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Drafted" } })).Expect(HttpStatusCode.OK);
        var draft = await Entries.CreateAsync(host, Entries.Article("draft", "Draft", author, parent: root));
        var norwegian = await Entries.CreateAsync(host, Entries.Article("norsk", "Norsk", author, parent: root, locale: "nb"));
        var landing = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("landing", site: "main"));
        Guid[] asked = [.. new[] { landing, norwegian, root, author, hero, draft }.Select(Guid.Parse)];

        var answer = await ReadAsync(host, asked);

        Assert.Empty(answer.Rest);
        Assert.Equal(asked, answer.Items.Select(i => i.Id));
        foreach (var item in answer.Items)
        {
            foreach (var view in item.Locales)
            {
                var get = await host.Executor.ExecuteAsync(new GetEntry { Entry = new EntryRef(item.Id), Locale = view.Locale }, new ExecutionOptions(host.Actor), Ct);
                Assert.Equal(Comparable(host, get), Comparable(host, view));
            }
        }
        IEnumerable<string?> Locales(string id) => answer.Items.Single(i => i.Id == Guid.Parse(id)).Locales.Select(l => l.Locale);
        Assert.Equal(["en", "nb"], Locales(root));
        Assert.Equal(["nb"], Locales(norwegian));
        // The reference names its target and nothing it says.
        var stub = answer.Items.Single(i => i.Id == Guid.Parse(root)).Locales[0].Fields["author"]!;
        Assert.Equal((author, "author", null), ((string?)stub["id"], (string?)stub["type"], (string?)stub["sys"]!["title"]));
    }

    [Fact]
    public async Task An_entry_that_is_not_there_is_left_out()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var deleted = await Entries.CreateAsync(host, Entries.Author("Gone"));
        (await host.Authoring.PostConfirmed($"entries/{deleted}/delete")).Expect(HttpStatusCode.OK);
        var changeset = Guid.Parse(await Cs.CreateAsync(host));
        var elsewhere = (await host.ExecuteAsync(new CreateEntry { Type = "author", Changeset = changeset, Fields = new JsonObject { ["name"] = "Elsewhere" } })).Entry.Id;

        var answer = await ReadAsync(host, Guid.Parse(deleted), elsewhere, Guid.NewGuid(), Guid.Parse(author), Guid.Parse(author));

        Assert.Equal([Guid.Parse(author)], answer.Items.Select(i => i.Id));
        Assert.Empty(answer.Rest);
    }

    [Fact]
    public async Task Entries_an_answer_has_no_room_for_come_back_in_rest()
    {
        await using var host = await Hosts.StartAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            ids.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Author($"A{i}", new string('a', 1_500_000)))));
        }
        var read = new List<Guid>();
        for (IReadOnlyList<Guid> left = ids; left.Count > 0;)
        {
            var answer = await ReadAsync(host, left);
            Assert.InRange(answer.Items.Count, 1, 2);
            read.AddRange(answer.Items.Select(i => i.Id));
            Assert.Equal(left.Skip(answer.Items.Count), answer.Rest);
            left = answer.Rest;
        }
        Assert.Equal(ids, read);
    }

    [Fact]
    public async Task Many_entries_cost_the_statements_of_one()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var ids = new List<Guid> { Guid.Parse(root) };
        await ReadAsync(host, ids);
        var one = await Database.StatementsAsync(host, () => ReadAsync(host, ids));
        for (var i = 0; i < 20; i++)
        {
            ids.Add(Guid.Parse(await Entries.CreateAndPublishAsync(host, Entries.Article($"page-{i}", $"Page {i}", author, parent: root))));
        }
        Assert.Equal(one, await Database.StatementsAsync(host, () => ReadAsync(host, ids)));
    }
}
