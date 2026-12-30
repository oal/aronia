using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Aronia.Assistant;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// entries.find with select (docs/spec/06-api.md#finding-entries): each summary carries the fields entries.get
/// returns for the same entry, in its summary locale and changeset, for the same actor, read in bulk.
/// </summary>
public sealed class FindEntriesSelectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject RichBody(Guid link, string text) => (JsonObject)JsonNode.Parse($$"""
        { "type": "doc", "attrs": { "schemaVersion": 1 }, "content": [
            { "type": "paragraph", "content": [
              { "type": "text", "text": "{{text}} " },
              { "type": "text", "text": "link", "marks": [ { "type": "link", "attrs": { "kind": "internal", "ref": { "id": "{{link}}" } } } ] } ] } ] }
        """)!;

    private static Task<EntryView> GetAsync(AroniaTestHost host, EntrySummary summary, Guid? changeset, Actor actor)
    {
        var input = new GetEntry { Entry = new EntryRef(summary.Id), Locale = summary.Locale, Changeset = changeset };
        return host.Executor.ExecuteAsync(input, new ExecutionOptions(actor), Ct);
    }

    private static async Task<(string Author, string Root, string Child, string Changeset)> SeedAsync(AroniaTestHost host)
    {
        var author = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["fields"] = new JsonObject
            {
                ["name"] = "Kari", ["bio"] = "Kari's bio", ["email"] = "kari@example.org", ["internalNote"] = "Not in the admin",
            },
        });
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "tag",
            ["fields"] = new JsonObject { ["label"] = "Guides" },
        });
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject
        {
            ["summary"] = "Root summary",
            ["body"] = RichBody(Guid.Parse(author), "Root body"),
            ["tags"] = new JsonArray(tag),
            ["seo"] = new JsonObject { ["title"] = "Root SEO", ["noIndex"] = true },
            ["sections"] = new JsonArray(new JsonObject
            {
                ["type"] = "hero",
                ["fields"] = new JsonObject { ["headline"] = "Embedded hero", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = author } },
            }),
        }));
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["heading"] = "Hjem", ["summary"] = "Norsk sammendrag", ["slug"] = "hjem", ["body"] = RichBody(Guid.Parse(author), "Norsk tekst") },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var child = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: root, extra: new JsonObject
        {
            ["summary"] = "Child summary",
            ["related"] = root,
        }));
        // A shared draft change, read by find/modulo the published entry.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Root draft summary" } })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, child, changeset, new JsonObject { ["heading"] = "Child in changeset" }, "en")).Expect(HttpStatusCode.OK);
        return (author, root, child, changeset);
    }

    private static async Task AssertFieldsEqualEntriesGetAsync(AroniaTestHost host, FindEntries input, IReadOnlyList<EntrySummary> items, Actor actor)
    {
        Assert.NotEmpty(items);
        foreach (var item in items)
        {
            var fields = item.Fields;
            Assert.NotNull(fields);
            var view = await GetAsync(host, item, input.Changeset, actor);
            foreach (var (key, value) in fields!)
            {
                Assert.True(view.Fields.ContainsKey(key), $"{key} isn't in entries.get's fields of {item.Id}");
                Assert.True(JsonNode.DeepEquals(view.Fields[key], value),
                    $"field {key} of {item.Id} in {item.Locale ?? "invariant"}: find {value?.ToJsonString() ?? "null"}, get {view.Fields[key]?.ToJsonString() ?? "null"}");
            }
            if (input.Select == "*" || input.Select is null)
            {
                Assert.True(JsonNode.DeepEquals(view.Fields, fields),
                    $"fields of {item.Id} in {item.Locale ?? "invariant"}: find {fields.ToJsonString()}, get {view.Fields.ToJsonString()}");
            }
        }
    }

    [Fact]
    public async Task Select_returns_the_fields_entries_get_returns_for_types_locales_drafts_changesets_references_and_components()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root, child, changeset) = await SeedAsync(host);
        var layer = Guid.Parse(changeset);
        var actor = host.Actor;

        // Without select nothing changes: no fields property at all.
        var plain = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Limit = 100 }, new ExecutionOptions(actor), Ct);
        Assert.NotEmpty(plain.Items);
        Assert.All(plain.Items, item => Assert.Null(item.Fields));

        // Every type, with *, equality with entries.get.
        var all = await host.Executor.ExecuteAsync(new FindEntries { Select = "*", Limit = 100 }, new ExecutionOptions(actor), Ct);
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Select = "*" }, all.Items, actor);

        // One type, a selection of some fields, including a reference and a component.
        var selected = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Select = "heading,author,sections,body,seo", Limit = 100 }, new ExecutionOptions(actor), Ct);
        Assert.Equal(2, selected.Items.Count);
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Select = "heading,author,sections,body,seo" }, selected.Items, actor);
        foreach (var item in selected.Items)
        {
            var fields = item.Fields!;
            Assert.Equal(["author", "body", "heading", "sections", "seo"], fields.Select(p => p.Key).Order(StringComparer.Ordinal));
            Assert.Equal("Kari", (string?)fields["author"]!["sys"]!["title"]);
        }
        var selectedRoot = selected.Items.Single(i => i.Id.ToString() == root);
        Assert.Equal("Embedded hero", (string?)selectedRoot.Fields!["sections"]![0]!["fields"]!["headline"]);
        // The root has the draft summary; selecting a field not asked for leaves it out.
        var summary = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Select = "summary", Limit = 100 }, new ExecutionOptions(actor), Ct);
        Assert.Equal("Root draft summary", (string?)summary.Items.Single(i => i.Id.ToString() == root).Fields!["summary"]);
        Assert.All(summary.Items, item => Assert.Equal(["summary"], item.Fields!.Select(p => p.Key)));

        // The summary's locale (nb), equality with entries.get in nb.
        var norwegian = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Locale = "nb", Select = "*", Limit = 100 }, new ExecutionOptions(actor), Ct);
        var nb = Assert.Single(norwegian.Items);
        Assert.Equal(root, nb.Id.ToString());
        Assert.Equal("nb", nb.Locale);
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Locale = "nb" }, norwegian.Items, actor);
        Assert.Equal("Hjem", (string?)nb.Fields!["heading"]);

        // Through a changeset, equality with entries.get through it.
        var inChangeset = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Changeset = layer, Select = "*", Limit = 100 }, new ExecutionOptions(actor), Ct);
        Assert.Contains(inChangeset.Items, item => item.Id.ToString() == child && (string?)item.Fields!["heading"] == "Child in changeset");
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Changeset = layer }, inChangeset.Items, actor);

        // The author's retired and computed fields: equality with entries.get.
        var authors = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Select = "*", Limit = 100 }, new ExecutionOptions(actor), Ct);
        var authorItem = Assert.Single(authors.Items);
        Assert.Equal(author, authorItem.Id.ToString());
        Assert.True(authorItem.Fields!.ContainsKey("nickname"));
        Assert.Null(authorItem.Fields["nickname"]);
        Assert.Equal("Email: kari@example.org", (string?)authorItem.Fields["emailLine"]);
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Type = ["author"] }, authors.Items, actor);

        // Over HTTP: select binds and fields are in the JSON response; without it they are absent.
        var http = (await host.Authoring.GetJson("entries?type=article&select=heading,summary&limit=100")).Expect(HttpStatusCode.OK).Json;
        Assert.All(http["items"]!.AsArray(), item =>
        {
            Assert.NotNull(item!["fields"]!["heading"]);
            Assert.NotNull(item!["fields"]!["summary"]);
            Assert.False(item["fields"]!.AsObject().ContainsKey("body"));
        });
        var plainHttp = (await host.Authoring.GetJson("entries?type=article&limit=100")).Expect(HttpStatusCode.OK).Json;
        Assert.All(plainHttp["items"]!.AsArray(), item => Assert.False(item!.AsObject().ContainsKey("fields")));
    }

    [Fact]
    public async Task Select_in_a_changeset_reads_a_shared_draft_only_entry_as_entries_get_does()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        var onlyShared = await Entries.CreateAsync(host, Entries.Article("shared", "Shared draft only", author, parent: root));
        var changeset = await Cs.CreateAsync(host);
        var layer = Guid.Parse(changeset);
        var found = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Changeset = layer, Select = "*", Limit = 100 }, new ExecutionOptions(host.Actor), Ct);
        var item = found.Items.Single(i => i.Id.ToString() == onlyShared);
        Assert.Equal("shared", item.Layer);
        Assert.Equal("Shared draft only", item.Title);
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Changeset = layer }, [item], host.Actor);
    }

    [Fact]
    public async Task Select_with_an_actor_that_withholds_personal_data_matches_entries_get()
    {
        await using var host = await Hosts.StartAsync();
        var (author, _, _, _) = await SeedAsync(host);
        var withholding = host.Actor with { WithholdsPersonalData = true };
        var found = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author", "article"], Select = "*", Limit = 100 }, new ExecutionOptions(withholding), Ct);
        Assert.Equal(3, found.Items.Count);
        var authorItem = found.Items.Single(i => i.Id.ToString() == author);
        Assert.False(authorItem.Fields!.ContainsKey("email"));
        Assert.False(authorItem.Fields.ContainsKey("emailLine"));
        Assert.True(authorItem.Fields.ContainsKey("nickname"));
        Assert.Equal(["email", "emailLine"], authorItem.Withheld);
        var selected = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Select = "email,emailLine,nickname", Limit = 100 }, new ExecutionOptions(withholding), Ct);
        var selectedAuthor = selected.Items.Single();
        Assert.Equal(["nickname"], selectedAuthor.Fields!.Select(p => p.Key));
        Assert.Equal(["email", "emailLine"], selectedAuthor.Withheld);
        var plainSelected = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Select = "email,nickname", Limit = 100 }, new ExecutionOptions(withholding), Ct);
        Assert.Equal(["nickname"], plainSelected.Items.Single().Fields!.Select(p => p.Key));
        Assert.Equal(["email"], plainSelected.Items.Single().Withheld);
        var nameOnly = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Select = "name", Limit = 100 }, new ExecutionOptions(withholding), Ct);
        Assert.Null(nameOnly.Items.Single().Withheld);
        // Compare only what was selected in each case: entries.get gives the whole view.
        foreach (var item in found.Items)
        {
            var view = await GetAsync(host, item, null, withholding);
            Assert.Equal(view.Withheld ?? [], item.Withheld ?? []);
            foreach (var (key, value) in item.Fields!)
            {
                Assert.True(JsonNode.DeepEquals(view.Fields[key], value), $"{key} of {item.Id}: find {value?.ToJsonString() ?? "null"}, get {view.Fields[key]?.ToJsonString() ?? "null"}");
            }
        }
        // The assistant's find_entries tool carries the same withheld names for the selected fields.
        var assistant = host.Actor with { WithholdsPersonalData = true, Agent = true, Assistant = true };
        var tools = new AssistantTools(host.Executor, Microsoft.Extensions.Logging.Abstractions.NullLogger<AssistantTools>.Instance, host.Clock);
        var outcome = Assert.IsType<ToolOutcome.Done>(await tools.RunAsync(assistant, "find_entries",
            new JsonObject { ["type"] = new JsonArray("author"), ["select"] = "email,nickname,name", ["limit"] = 100 }, null, Ct));
        var assistantItem = outcome.Data["items"]![0]!;
        Assert.Equal(["name", "nickname"], assistantItem["fields"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["email"], assistantItem["withheld"]!.AsArray().Select(p => (string?)p));
        // A direct check of the executor's withholding over a select result (an actor that reads no content can't run entries.find).
        var list = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Select = "email,name", Limit = 100 }, new ExecutionOptions(host.Actor), Ct);
        Assert.Contains("kari@example.org", list.Items.Single().Fields!.ToJsonString(), StringComparison.Ordinal);
        var writing = host.Actor with
        {
            Permissions = [.. Aronia.Operations.Access.Permissions.BuiltIn.Where(p => p != Aronia.Operations.Access.Permissions.ContentRead)],
        };
        var schema = host.Services.GetRequiredService<Aronia.Schema.SchemaRegistry>().Schema;
        var withheld = Assert.IsType<EntryList>(EntryLoader.Withhold(writing, schema, list));
        Assert.DoesNotContain(withheld.Items.Single().Fields!, f => f.Value is not null);
        Assert.Equal(["name", "email"], withheld.Items.Single().Withheld);
        Assert.DoesNotContain("kari@example.org", withheld.Items.Single().Fields!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_only_some_types_have_is_absent_from_the_others_fields()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root, _, _) = await SeedAsync(host);
        var found = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article", "author"], Select = "heading,name", Limit = 100 }, new ExecutionOptions(host.Actor), Ct);
        var article = found.Items.Single(i => i.Id.ToString() == root);
        var authorItem = found.Items.Single(i => i.Id.ToString() == author);
        Assert.Equal(["heading"], article.Fields!.Select(p => p.Key));
        Assert.Equal(["name"], authorItem.Fields!.Select(p => p.Key));
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Select = "heading,name" }, found.Items, host.Actor);
    }

    [Fact]
    public async Task Bad_select_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        await SeedAsync(host);
        var cases = new (string Select, string Reason, string Message)[]
        {
            ("nope", "badSelect", "none of the asked types has a field 'nope'"),
            ("heading{summary}", "badSelect", "aren't supported here"),
            ("author{name}", "badSelect", "aren't supported here"),
            ("...article{heading}", "badSelect", "aren't supported here"),
            ("hero:card", "badSelect", "aren't supported here"),
            ("sys", "badSelect", "isn't supported here"),
        };
        foreach (var (select, reason, message) in cases)
        {
            var refused = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() =>
                host.Executor.ExecuteAsync(new FindEntries { Type = ["article", "author"], Select = select }, new ExecutionOptions(host.Actor), Ct));
            Assert.Equal(Aronia.Problems.ProblemCode.Usage, refused.Problem.Code);
            Assert.Equal(reason, refused.Problem.Reason);
            Assert.Contains(message, refused.Problem.Detail, StringComparison.Ordinal);
            Assert.Equal("/select", refused.Problem.Errors[0].Pointer);
        }
        // A key another type has is fine when that type isn't asked.
        var refusedToo = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() =>
            host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Select = "heading" }, new ExecutionOptions(host.Actor), Ct));
        Assert.Equal("badSelect", refusedToo.Problem.Reason);

        // Deleted entries can't be read with select: entries.get doesn't read them either.
        foreach (var input in new[] { new FindEntries { Select = "*", Deleted = true }, new FindEntries { Select = "*", Status = "deleted" } })
        {
            var refused = await Assert.ThrowsAsync<Aronia.Problems.ProblemException>(() =>
                host.Executor.ExecuteAsync(input, new ExecutionOptions(host.Actor), Ct));
            Assert.Equal(Aronia.Problems.ProblemCode.Usage, refused.Problem.Code);
            Assert.Equal("badInput", refused.Problem.Reason);
            Assert.Equal("/select", refused.Problem.Errors[0].Pointer);
        }
    }

    [Fact]
    public async Task A_page_ends_early_past_the_size_limit_and_walks_every_entry_once_in_every_sort()
    {
        await using var host = await Hosts.StartAsync();
        const int total = 8;
        var text = new string('a', 600_000);
        for (var i = 0; i < total; i++)
        {
            await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "author",
                ["fields"] = new JsonObject { ["name"] = $"Author {i}", ["bio"] = text },
            });
        }
        foreach (var sort in new[] { "-createdAt", "createdAt", "-updatedAt", "updatedAt", "-title", "title" })
        {
            var all = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Sort = sort, Limit = 100 }, new ExecutionOptions(host.Actor), Ct);
            Assert.Equal(total, all.Items.Count);
            var expected = all.Items.Select(i => i.Id).ToList();

            var walked = new List<Guid>();
            var pages = 0;
            string? cursor = null;
            do
            {
                var page = await host.Executor.ExecuteAsync(new FindEntries
                {
                    Type = ["author"], Sort = sort, Select = "bio", Limit = 100, Cursor = cursor,
                }, new ExecutionOptions(host.Actor), Ct);
                Assert.NotEmpty(page.Items);
                pages++;
                walked.AddRange(page.Items.Select(i => i.Id));
                Assert.All(page.Items, item =>
                {
                    Assert.NotNull(item.Fields);
                    Assert.Equal(["bio"], item.Fields!.Select(p => p.Key));
                });
                cursor = page.Next;
            }
            while (cursor is not null);
            Assert.True(pages > 1, $"{sort}: the page didn't end early");
            Assert.Equal(expected, walked);
            Assert.Equal(total, walked.Distinct().Count());
        }
        // At least one entry is returned even when it alone passes the limit.
        var huge = new string('b', FindEntriesHandler.MaxFieldsJson + 1);
        var only = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "author",
            ["fields"] = new JsonObject { ["name"] = "Huge", ["bio"] = huge },
        });
        var first = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Q = "Huge", Sort = "-createdAt", Select = "bio", Limit = 100 }, new ExecutionOptions(host.Actor), Ct);
        Assert.Equal(only, Assert.Single(first.Items).Id.ToString());
        Assert.Null(first.Next);
    }

    [Fact]
    public void The_mcp_shape_leaves_select_to_the_catalog_and_shortens_long_rich_text_in_fields()
    {
        var input = new JsonObject { ["select"] = "body" };
        var extras = Aronia.AspNetCore.AgentTools.TakeExtras("find_entries", input);
        Assert.True(extras.Entry);
        Assert.Equal("body", (string?)input["select"]);
        var longText = new string('x', 3000);
        var data = new JsonObject
        {
            ["items"] = new JsonArray(new JsonObject
            {
                ["fields"] = new JsonObject
                {
                    ["heading"] = "Long",
                    ["body"] = new JsonObject
                    {
                        ["type"] = "doc",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "paragraph",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = longText }),
                        }),
                    },
                },
            }),
        };
        var shaped = Aronia.AspNetCore.AgentTools.ShapeEntry(data, extras);
        Assert.Equal("Long", (string?)shaped["items"]![0]!["fields"]!["heading"]);
        Assert.True((bool?)shaped["items"]![0]!["fields"]!["body"]!["$truncated"]);
        Assert.DoesNotContain(longText, shaped.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>Records the ids FindEntries loads with GetEntryInputsAsync and how often it read sizes.</summary>
    private class SeenLoads : DispatchProxy
    {
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<Session>k__BackingField")]
        private static extern ref IStorageSession SessionOf(OperationContext ctx);

        private object _inner = null!;
        private IContentStore? _content;
        public List<Guid> Loaded { get; } = [];
        public int SizeReads { get; private set; }
        public DraftsOf? Drafts { get; private set; }
        public List<Guid> Whole { get; } = [];

        public static SeenLoads Of(OperationContext ctx)
        {
            ref var session = ref SessionOf(ctx);
            var content = Create<IContentStore, SeenLoads>();
            var seen = (SeenLoads)(object)content;
            seen._inner = session.Content;
            var proxy = Create<IStorageSession, SeenLoads>();
            (((SeenLoads)(object)proxy)._inner, ((SeenLoads)(object)proxy)._content) = (session, content);
            session = proxy;
            return seen;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_content is not null && targetMethod!.Name == "get_Content")
            {
                return _content;
            }
            if (targetMethod!.Name == nameof(IContentStore.GetEntrySizesAsync))
            {
                SizeReads++;
            }
            if (targetMethod.Name == nameof(IContentStore.GetEntryInputsAsync))
            {
                Loaded.AddRange((IReadOnlyCollection<Guid>)args![0]!);
                Drafts = (DraftsOf?)args[3];
            }
            if (targetMethod.Name == nameof(IContentStore.GetReferencedAsync))
            {
                Whole.AddRange((IReadOnlyCollection<Guid>?)args![3] ?? []);
            }
            return targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }

    [Fact]
    public async Task A_page_of_large_entries_ends_early_for_a_small_selected_field_and_loads_only_what_fits()
    {
        await using var host = await Hosts.StartAsync();
        var text = new string('a', 1_500_000);
        for (var i = 0; i < 5; i++)
        {
            await Entries.CreateAsync(host, new JsonObject
            {
                ["type"] = "author",
                ["fields"] = new JsonObject { ["name"] = $"A{i}", ["bio"] = text },
            });
        }
        var expected = (await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Limit = 100 }, new ExecutionOptions(host.Actor), Ct))
            .Items.Select(i => i.Id).ToList();
        Assert.Equal(5, expected.Count);

        // With select on a small field, a page still loads only the leading entries within the budget (two of 1.5 MB each).
        var recorded = new List<Guid>();
        var sizeReads = 0;
        var page = default(EntryList);
        var operation = host.Services.GetRequiredService<OperationCatalog>().Get(typeof(FindEntries));
        await host.Executor.RunInTransactionAsync(operation, host.Actor,
            new FindEntries { Type = ["author"], Select = "name", Limit = 100 }, async (ctx, ct) =>
            {
                var seen = SeenLoads.Of(ctx);
                page = await operation.Invoke(host.Services, new FindEntries { Type = ["author"], Select = "name", Limit = 100 }, ctx, ct) as EntryList
                    ?? throw new InvalidOperationException("expected an EntryList");
                recorded = seen.Loaded;
                sizeReads = seen.SizeReads;
            }, Ct);
        Assert.Equal(1, sizeReads);
        Assert.InRange(page!.Items.Count, 1, 3);
        Assert.Equal(page.Items.Select(i => i.Id), recorded);
        Assert.NotNull(page.Next);
        Assert.All(page.Items, item =>
        {
            Assert.Equal(["name"], item.Fields!.Select(p => p.Key));
            Assert.Null(item.Withheld);
        });

        // Walking every page gives every entry once, in the unbounded order.
        var walked = new List<Guid>();
        string? cursor = null;
        do
        {
            var next = await host.Executor.ExecuteAsync(new FindEntries { Type = ["author"], Select = "name", Limit = 100, Cursor = cursor },
                new ExecutionOptions(host.Actor), Ct);
            Assert.NotEmpty(next.Items);
            walked.AddRange(next.Items.Select(i => i.Id));
            cursor = next.Next;
        }
        while (cursor is not null);
        Assert.Equal(expected, walked);
        Assert.Equal(5, walked.Distinct().Count());
    }

    private static async Task<(EntryList Page, SeenLoads Seen)> SeenAsync(AroniaTestHost host, FindEntries input)
    {
        var operation = host.Services.GetRequiredService<OperationCatalog>().Get(typeof(FindEntries));
        (EntryList, SeenLoads)? result = null;
        await host.Executor.RunInTransactionAsync(operation, host.Actor, input, async (ctx, ct) =>
        {
            var seen = SeenLoads.Of(ctx);
            result = ((EntryList)(await operation.Invoke(host.Services, input, ctx, ct))!, seen);
        }, Ct);
        return result!.Value;
    }

    private static async Task<List<Guid>> WalkAsync(AroniaTestHost host, FindEntries input)
    {
        var walked = new List<Guid>();
        do
        {
            var page = await host.Executor.ExecuteAsync(input, new ExecutionOptions(host.Actor), Ct);
            Assert.NotEmpty(page.Items);
            walked.AddRange(page.Items.Select(i => i.Id));
            input = input with { Cursor = page.Next };
        }
        while (input.Cursor is not null);
        return walked;
    }

    [Fact]
    public async Task Drafts_of_other_changesets_are_not_loaded_and_do_not_end_a_page()
    {
        await using var host = await Hosts.StartAsync();
        var changeset = await Cs.CreateAsync(host);
        for (var i = 0; i < 4; i++)
        {
            var id = await Entries.CreateAndPublishAsync(host, Entries.Author($"A{i}", "small"));
            (await Cs.PatchAsync(host, id, changeset, new JsonObject { ["bio"] = new string('a', 1_500_000) }, "en")).Expect(System.Net.HttpStatusCode.OK);
        }
        var input = new FindEntries { Type = ["author"], Select = "name", Limit = 100 };
        var (page, seen) = await SeenAsync(host, input);
        Assert.Equal(4, page.Items.Count);
        Assert.Null(page.Next);
        Assert.Equal(new DraftsOf(null), seen.Drafts);

        var asked = input with { Changeset = Guid.Parse(changeset) };
        (page, seen) = await SeenAsync(host, asked);
        Assert.InRange(page.Items.Count, 1, 2);
        Assert.Equal(new DraftsOf(asked.Changeset), seen.Drafts);
        Assert.Equal(4, (await WalkAsync(host, asked)).Distinct().Count());
    }

    [Fact]
    public async Task A_page_ends_before_the_entry_whose_shared_components_do_not_fit()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        for (var i = 0; i < 5; i++)
        {
            var hero = await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "hero", ["locale"] = "en",
                ["fields"] = new JsonObject { ["headline"] = $"H{i}", ["raw"] = new JsonObject { ["t"] = new string('a', 1_500_000) } },
            });
            await Entries.CreateAsync(host, Entries.Article($"p{i}", $"P{i}", author, parent: root,
                extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["ref"] = hero }) }));
        }
        foreach (var select in new[] { "heading", "sections" })
        {
            var input = new FindEntries { Type = ["article"], Select = select, Limit = 100 };
            var (page, seen) = await SeenAsync(host, input);
            // The root has no component, and entries made in the same instant come in the order of their ids.
            Assert.Equal(2, page.Items.Count(i => i.Id.ToString() != root));
            Assert.NotNull(page.Next);
            Assert.Equal(2, seen.Whole.Count);
            var expected = (await host.Executor.ExecuteAsync(input with { Select = null }, new ExecutionOptions(host.Actor), Ct)).Items.Select(i => i.Id);
            Assert.Equal(expected, await WalkAsync(host, input));
        }
        var first = await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Select = "*", Limit = 100 }, new ExecutionOptions(host.Actor), Ct);
        await AssertFieldsEqualEntriesGetAsync(host, new FindEntries { Select = "*" }, first.Items, host.Actor);
    }

    private static async Task<long> CountRoundTripsAsync(AroniaTestHost host, Func<Task> action)
    {
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            await action();
            return sqlite.StatementCount - before;
        }
        var database = new Npgsql.NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await action();
        return Interlocked.Read(ref count);
    }

    [Fact]
    public async Task A_page_of_50_with_fields_costs_the_same_round_trips_as_one_entry_with_fields()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var root = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        async Task FindAsync() =>
            await host.Executor.ExecuteAsync(new FindEntries { Type = ["article"], Select = "heading,author,body", Limit = 100 }, new ExecutionOptions(host.Actor), Ct);
        await FindAsync();
        var one = await CountRoundTripsAsync(host, FindAsync);
        for (var i = 1; i < 50; i++)
        {
            await Entries.CreateAndPublishAsync(host, Entries.Article($"page-{i}", $"Page {i}", author, parent: root));
        }
        await FindAsync();
        var fifty = await CountRoundTripsAsync(host, FindAsync);
        TestContext.Current.TestOutputHelper?.WriteLine($"round trips: 1 entry = {one}, 50 entries = {fifty}");
        Assert.Equal(one, fifty);
    }
}
