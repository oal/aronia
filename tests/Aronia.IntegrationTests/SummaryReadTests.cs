using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Lists of entries read what they show of each (<see cref="EntryLoader.SummaryInputsAsync"/>), never its texts, and answer what they would from the
/// whole entries: titles, states, addresses and content hashes (an asset's file: the media tests), also where a value is stored under a key its field had before.
/// </summary>
public sealed class SummaryReadTests
{
    /// <summary>In every text that no list shows.</summary>
    private const string Long = "a long text nobody lists";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Passes on every call to an operation's storage, and keeps the stored values <c>GetEntryInputsAsync</c> gives; with whole entries on request.</summary>
    private class SeenInputs : DispatchProxy
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Session>k__BackingField")]
        private static extern ref IStorageSession SessionOf(OperationContext ctx);

        private object _inner = null!;
        private IContentStore? _content;
        private bool _whole;

        public List<JsonObject> Data { get; } = [];

        public static SeenInputs Of(OperationContext ctx, bool whole)
        {
            ref var session = ref SessionOf(ctx);
            var content = Create<IContentStore, SeenInputs>();
            var seen = (SeenInputs)(object)content;
            (seen._inner, seen._whole) = (session.Content, whole);
            var proxy = Create<IStorageSession, SeenInputs>();
            (((SeenInputs)(object)proxy)._inner, ((SeenInputs)(object)proxy)._content) = (session, content);
            session = proxy;
            return seen;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_content is not null && targetMethod!.Name == "get_Content")
            {
                return _content;
            }
            return targetMethod!.Name == nameof(IContentStore.GetEntryInputsAsync)
                ? ReadAsync((IContentStore)_inner, (IReadOnlyCollection<Guid>)args![0]!, (IReadOnlyCollection<string>?)args[2])
                : targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }

        private async ValueTask<IReadOnlyDictionary<Guid, EntryInputs>> ReadAsync(IContentStore store, IReadOnlyCollection<Guid> ids, IReadOnlyCollection<string>? onlyKeys)
        {
            var read = await store.GetEntryInputsAsync(ids, Ct, _whole ? null : onlyKeys);
            Data.AddRange(read.Values.SelectMany(i => i.Drafts.Select(d => d.Data).Concat(i.Versions.Concat(i.LastVersions).Select(v => v.Data))));
            return read;
        }
    }

    private static async Task<(string Answer, List<JsonObject> Data)> RunAsync(AroniaTestHost host, object input, bool whole)
    {
        var operation = host.Services.GetRequiredService<OperationCatalog>().Get(input.GetType());
        var answer = "";
        List<JsonObject> data = [];
        await host.Services.GetRequiredService<OperationExecutor>().RunInTransactionAsync(operation, host.Actor, input, async (ctx, ct) =>
        {
            var seen = SeenInputs.Of(ctx, whole);
            answer = JsonSerializer.Serialize(await operation.Invoke(host.Services, input, ctx, ct), operation.ResultType, AroniaJson.Context);
            data = seen.Data;
        }, Ct);
        return (answer, data);
    }

    /// <summary>Every operation that lists entries: none reads a long text, and each answers as it does from whole entries.</summary>
    private static async Task<Dictionary<string, string>> CheckAsync(AroniaTestHost host, string site, string changeset, string used)
    {
        await host.Services.GetRequiredService<SearchIndexer>().RebuildAsync(Ct);
        var layer = Guid.Parse(changeset);
        var answers = new Dictionary<string, string>();
        foreach (var (name, input) in new (string, object)[]
        {
            ("find", new FindEntries { Limit = 100 }),
            ("find in the changeset", new FindEntries { Limit = 100, Changeset = layer }),
            ("search", new SearchEntries { Q = "listed", Limit = 50 }),
            ("search in the changeset", new SearchEntries { Q = "listed", Limit = 50, Changeset = layer }),
            ("whereUsed", new WhereUsed { Entry = Guid.Parse(used) }),
            ("whereUsed in the changeset", new WhereUsed { Entry = Guid.Parse(used), Changeset = layer }),
            ("tree", new GetSiteTree { Site = site }),
            ("tree in the changeset", new GetSiteTree { Site = site, Changeset = layer }),
            ("compare", new CompareChangeset { Changeset = layer }),
            ("changeset", new GetChangeset { Changeset = layer }),
            ("changesets", new ListChangesets()),
        })
        {
            var (answer, data) = await RunAsync(host, input, whole: false);
            var (expected, whole) = await RunAsync(host, input, whole: true);
            Assert.Equal(expected, answer);
            Assert.Equal(whole.Count, data.Count);
            Assert.DoesNotContain(data, d => d.ToJsonString().Contains(Long, StringComparison.Ordinal));
            if (whole.Count > 0 && name != "changesets")
            {
                Assert.Contains(whole, d => d.ToJsonString().Contains(Long, StringComparison.Ordinal));
            }
            answers[name] = answer;
        }
        return answers;
    }

    private static JsonObject Text(string text) => (JsonObject)JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [ { "type": "paragraph", "content": [ { "type": "text", "text": "{{text}}" } ] } ] }
        """)!;

    private static JsonObject LongTexts() => new() { ["summary"] = Long, ["body"] = Text(Long) };

    [Fact]
    public async Task Lists_read_no_long_text_and_answer_as_from_whole_entries()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Listed author", Long));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Listed home", author, extra: LongTexts()));
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Listed child", author, parent: root, extra: LongTexts()));
        var taken = await Entries.CreateAndPublishAsync(host, Entries.Article("taken", "Listed and taken down", author, parent: root, extra: LongTexts()));
        (await host.Authoring.PostConfirmed($"entries/{taken}/unpublish")).Expect(HttpStatusCode.OK);
        await Entries.CreateAsync(host, Entries.Article("drafted", "Listed draft", author, parent: root, extra: LongTexts()));
        (await Cs.PatchAsync(host, child, null, new JsonObject { ["heading"] = "Listed child, renamed", ["summary"] = Long + "!" }, "en")).Expect(HttpStatusCode.OK);
        var landing = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("landing", "Listed landing", "main", extra: LongTexts()));

        // A product's address hangs under its category: the content hash reads which.
        async Task<string> CategoryAsync(string name) => await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category", ["locale"] = "en", ["fields"] = new JsonObject { ["name"] = name, ["slug"] = name.ToLowerInvariant(), ["title"] = name },
        });
        var (tables, chairs) = (await CategoryAsync("Tables"), await CategoryAsync("Chairs"));
        async Task<string> ProductAsync(string slug) => await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = "Listed " + slug, ["category"] = tables },
        });
        var (oak, ash) = (await ProductAsync("oak"), await ProductAsync("ash"));

        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, root, changeset, new JsonObject { ["heading"] = "Listed home, changed", ["body"] = Text(Long + "?") }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Listed author, changed" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, landing, changeset, new JsonObject { ["summary"] = Long + "?" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, oak, changeset, new JsonObject { ["category"] = chairs })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, ash, changeset, new JsonObject { ["name"] = "Listed ash, changed" })).Expect(HttpStatusCode.OK);

        var answers = await CheckAsync(host, "docs", changeset, author);
        Assert.Contains("Listed child, renamed", answers["find"], StringComparison.Ordinal);
        Assert.Contains("Listed and taken down", answers["tree"], StringComparison.Ordinal);
        Assert.Contains("Listed home, changed", answers["changeset"], StringComparison.Ordinal);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Contains("Listed home, changed", (await CheckAsync(host, "docs", changeset, author))["compare"], StringComparison.Ordinal);
    }

    /// <summary>The title stored under the key its field had when it was written, which is another field's now.</summary>
    [Fact]
    public async Task A_title_stored_under_a_key_another_field_has_now_is_listed()
    {
        // Under "first", the title of no other type, so that nothing else has the lists read that key.
        static Action<JsonObject> Model(string title, bool reused) => m =>
        {
            var article = SchemaPlanTests.Type(m, "article");
            var heading = EditedModel.Field(m, "article", "heading");
            (heading["key"], article["titleField"]) = (title, title);
            heading["renamedFrom"] = title == "first" ? new JsonArray("heading") : new JsonArray("heading", "first");
            if (reused)
            {
                var other = EditedModel.Field(m, "article", "summary").DeepClone().AsObject();
                (other["key"], other["searchable"]) = ("first", null);
                article["fields"]!.AsArray().Add((JsonNode)other);
            }
        };
        EditedModel.Use(Model("first", false));
        await using var first = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(first, Entries.Author("Listed author", Long));
        var root = await Entries.CreateAndPublishAsync(first, Entries.Article("home", "Listed home", author, extra: LongTexts()));
        var child = await Entries.CreateAndPublishAsync(first, Entries.Article("child", "Listed child", author, parent: root, extra: LongTexts()));
        (await Cs.PatchAsync(first, child, null, new JsonObject { ["heading"] = "Listed child, renamed" }, "en")).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(first);
        (await Cs.PatchAsync(first, root, changeset, new JsonObject { ["summary"] = Long + "?" }, "en")).Expect(HttpStatusCode.OK);

        EditedModel.Use(Model("second", false));
        await using var renamed = await first.RestartAsync();
        await CheckTitlesAsync(renamed);
        EditedModel.Use(Model("second", true));
        await using var reused = await renamed.RestartAsync();
        await CheckTitlesAsync(reused);

        async Task CheckTitlesAsync(AroniaTestHost host)
        {
            var answers = await CheckAsync(host, "docs", changeset, author);
            Assert.Contains("Listed child, renamed", answers["tree"], StringComparison.Ordinal);
            Assert.All(new[] { "find", "tree", "changeset", "compare" }, name => Assert.Contains("\"Listed home\"", answers[name], StringComparison.Ordinal));
        }
    }
}
