using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;
using static Aronia.IntegrationTests.RunningHostTests;

namespace Aronia.IntegrationTests;

/// <summary>
/// How long a text may be that an index holds (docs/spec/04-schema.md#editor-and-query-metadata): the same on every storage, at the limit
/// and a byte over it, with random text, which doesn't compress (Postgres' limit is on what an index stores).
/// </summary>
public sealed class IndexedTextTests
{
    private const string Letters = "abcdefghijklmnopqrstuvwxyz0123456789";

    private static string Text(int bytes) => "a" + string.Concat(Enumerable.Range(1, bytes - 1).Select(_ => Letters[Random.Shared.Next(Letters.Length)]));

    /// <summary>Text of three bytes a character, but for the last ones.</summary>
    private static string Wide(int bytes) => string.Concat(Enumerable.Range(0, bytes / 3).Select(_ => (char)Random.Shared.Next(0x4e00, 0x9fff))) + Text((bytes % 3) + 3)[..(bytes % 3)];

    private static JsonObject Create(string type, JsonObject fields, string? site = null)
    {
        var body = new JsonObject { ["type"] = type, ["fields"] = fields };
        if (site is not null)
        {
            body["site"] = site;
        }
        return body;
    }

    private static JsonObject Author(string handle) => Create("author", new JsonObject { ["name"] = Guid.NewGuid().ToString(), ["handle"] = handle });

    private static void Indexed(JsonObject manifest) => EditedModel.Field(manifest, "author", "handle")["filterable"] = true;

    private static Task<Reply> PublishAsync(AroniaTestHost host, string entry) => host.Authoring.PostJson($"entries/{entry}/publish");

    private static void Refused(Reply reply, string field, int bytes)
    {
        var problem = reply.Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        var error = Assert.Single(problem["errors"]!.AsArray())!;
        Assert.Equal("/fields/" + field, (string?)error["pointer"]);
        Assert.StartsWith($"'{field}' is {bytes} bytes; ", (string?)error["message"], StringComparison.Ordinal);
        Assert.Contains("at most 2048", (string?)error["message"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_text_and_a_slug_with_an_index_hold_2048_bytes(bool wide)
    {
        EditedModel.Use(Indexed);
        await using var host = await EditedModel.StartAsync();
        Func<int, string> text = wide ? Wide : Text;
        Assert.Equal(2048, Encoding.UTF8.GetByteCount(text(2048)));

        var longest = text(FieldValues.MaxIndexedBytes);
        var author = await Entries.CreateAndPublishAsync(host, Author(longest));
        // A byte more is a draft, which says so, and isn't published. What was published stays.
        var written = (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = text(2049) })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("fieldInvalid", "/fields/handle"), ((string?)written["warnings"]![0]!["code"], (string?)written["warnings"]![0]!["path"]));
        Refused(await PublishAsync(host, author), "handle", 2049);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en' AND doc -> 'fields' ->> 'handle' = $2",
            author, longest));
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = text(2048) })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, author)).Expect(HttpStatusCode.OK);

        // A field of the variants.
        var (_, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAsync(host, Entries.Article("a", "A", author, root, extra: new JsonObject { ["memberNote"] = text(2048) }));
        (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["memberNote"] = text(2049) }, "en")).Expect(HttpStatusCode.OK);
        Refused(await PublishAsync(host, article), "memberNote", 2049);

        if (!wide)
        {
            var home = await Routes.PageAsync(host, "home");
            (await Cs.PatchAsync(host, home, null, new JsonObject { ["alias"] = text(2048) })).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, home)).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(host, home, null, new JsonObject { ["alias"] = text(2049) })).Expect(HttpStatusCode.OK);
            Refused(await PublishAsync(host, home), "alias", 2049);
        }
    }

    [Fact]
    public async Task A_sortable_only_text_field_isnt_bound_to_the_value_index_length()
    {
        EditedModel.Use(m => EditedModel.Field(m, "landingPage", "tagline")["sortable"] = true);
        await using var host = await EditedModel.StartAsync();
        var longText = Text(4000);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject { ["tagline"] = longText }));
        var written = (await Cs.PatchAsync(host, home, null, new JsonObject { ["tagline"] = Text(4000) })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(written["warnings"]?.AsArray() ?? []);
        Assert.Equal(0, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_landingPage_tagline'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_f_landingPage_tagline'")));
        Assert.Equal(1, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_s_landingPage_tagline'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_s_landingPage_tagline'")));
    }

    [Fact]
    public async Task Adding_sortable_to_a_text_with_a_long_published_value_is_allowed_and_refreshes_its_key()
    {
        EditedModel.Use(_ => { });
        await using var first = await EditedModel.StartAsync();
        var longText = Text(4000);
        var home = await Entries.CreateAndPublishAsync(first, Entries.LandingPage("home", site: "main", extra: new JsonObject { ["tagline"] = longText }));
        EditedModel.Use(m => EditedModel.Field(m, "landingPage", "tagline")["sortable"] = true);
        await using var host = await first.RestartAsync();

        Assert.Equal(0, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_landingPage_tagline'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_f_landingPage_tagline'")));
        Assert.Equal(1, await Database.ScalarAsync(host, TestDb.Either(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_s_landingPage_tagline'",
            "SELECT count(*) FROM sqlite_master WHERE type = 'index' AND name = 'aronia_s_landingPage_tagline'")));
        var keys = JsonNode.Parse((await Database.ScalarTextAsync(host, TestDb.Either(
            "SELECT sort_keys::text FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en'",
            "SELECT sort_keys FROM published_documents WHERE entry_id = $1 AND locale = 'en'"), home))!)!.AsObject();
        Assert.Equal(SortKeys.Of(longText, "en"), (string?)keys["tagline"]);
    }

    [Fact]
    public async Task Text_that_would_compress_and_a_retired_field_are_held_to_it_too()
    {
        EditedModel.Use(Indexed);
        await using var first = await EditedModel.StartAsync();
        var repeated = await Entries.CreateAsync(first, Author(new string('a', 2049)));
        Refused(await PublishAsync(first, repeated), "handle", 2049);
        EditedModel.Use(m =>
        {
            Indexed(m);
            EditedModel.Field(m, "author", "handle")["retired"] = true;
        });
        await using var host = await first.RestartAsync();
        var refused = await PublishAsync(host, repeated);
        Refused(refused, "handle", 2049);
        Assert.Contains("leave [Filterable] (on a slug, [Sortable] too) off", (string?)refused.Json["hint"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retired_field_s_longer_text_is_published_again_but_not_a_draft_s()
    {
        EditedModel.Use(Indexed);
        await using var first = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(first, Author("kari"));
        // From before there was a limit: an index holds it, since it compresses.
        await SetPublishedAsync(first, author, new string('a', 4000));
        var drafted = await Entries.CreateAndPublishAsync(first, Author("ola"));
        (await Cs.PatchAsync(first, drafted, null, new JsonObject { ["handle"] = Text(4000) })).Expect(HttpStatusCode.OK);
        EditedModel.Use(m =>
        {
            Indexed(m);
            EditedModel.Field(m, "author", "handle")["retired"] = true;
        });
        await using var host = await first.RestartAsync();
        var written = (await Cs.PatchAsync(host, author, null, new JsonObject { ["name"] = "Kari" })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(written["warnings"]?.AsArray() ?? []);
        (await PublishAsync(host, author)).Expect(HttpStatusCode.OK);

        var refused = await PublishAsync(host, drafted);
        Refused(refused, "handle", 4000);
        Assert.Contains("discard the draft", (string?)refused.Json["hint"], StringComparison.Ordinal);
        (await host.Authoring.PostConfirmed($"entries/{drafted}/drafts/discard", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, drafted, null, new JsonObject { ["name"] = "Ola" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, drafted)).Expect(HttpStatusCode.OK);

        // One the index doesn't hold, for whatever reason, is refused by the index itself.
        if (!SqliteTestStorage.Selected)
        {
            await Database.ExecuteAsync(host, "UPDATE aronia.versions SET data = jsonb_set(data, '{handle}', to_jsonb($2::text)) WHERE entry_id = $1::uuid AND locale = ''", drafted, Text(4000));
            (await Cs.PatchAsync(host, drafted, null, new JsonObject { ["name"] = "Ola N" })).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, drafted)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        }
    }

    [Fact]
    public async Task An_index_added_to_a_retired_field_with_longer_values_is_refused_with_what_helps()
    {
        static void Retired(JsonObject m) => EditedModel.Field(m, "author", "handle")["retired"] = true;
        EditedModel.Use(_ => { });
        await using var first = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(first, Author(Text(4000)));
        EditedModel.Use(Retired);
        await using var host = await first.RestartAsync();
        EditedModel.Use(m =>
        {
            Retired(m);
            Indexed(m);
        });
        var stopped = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync());
        Assert.Contains(author, stopped.Message, StringComparison.Ordinal);
        Assert.Contains("'handle' is retired, so nobody can shorten it", stopped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_computed_value_that_is_too_long_for_the_index_of_a_field_with_its_key_is_refused_with_what_helps()
    {
        static void Computed(JsonObject m) => EditedModel.Field(m, "landingPage", "heading").Remove("constraints");
        static void Stored(JsonObject m)
        {
            Computed(m);
            var type = SchemaPlanTests.Type(m, "landingPage");
            type["computed"]!.AsArray().Remove(type["computed"]!.AsArray().Single(c => (string?)c!["key"] == "headingUpper"));
            var field = EditedModel.Field(m, "author", "handle").DeepClone().AsObject();
            field["key"] = "headingUpper";
            type["fields"]!.AsArray().Add(field);
        }
        EditedModel.Use(Computed);
        await using var host = await EditedModel.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject { ["heading"] = Text(4000) }));
        void WithIndex(JsonObject m)
        {
            Stored(m);
            EditedModel.Field(m, "landingPage", "headingUpper")["filterable"] = true;
        }
        EditedModel.Use(WithIndex);
        var stopped = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync());
        Assert.Contains(home, stopped.Message, StringComparison.Ordinal);
        Assert.Contains("'headingUpper' is a computed value there", stopped.Message, StringComparison.Ordinal);

        // What it says helps.
        EditedModel.Use(Stored);
        await using var next = await host.RestartAsync();
        EditedModel.Use(WithIndex);
        await using var last = await OnceMadeAsync(() => next.StartReplicaAsync());
        Assert.Empty((await last.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray());
    }

    [Fact]
    public async Task A_changeset_says_so_when_it_is_validated_scheduled_and_published()
    {
        EditedModel.Use(Indexed);
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Author("kari"));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["handle"] = Text(4000) })).Expect(HttpStatusCode.OK);
        var validated = (await host.Authoring.PostJson($"changesets/{changeset}/validate", null)).Expect(HttpStatusCode.OK).Body!.ToJsonString();
        Assert.Contains("is 4000 bytes", validated, StringComparison.Ordinal);
        Refused(await host.Authoring.PostJson($"changesets/{changeset}/publish"), "handle", 4000);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Fact]
    public async Task A_list_with_an_index_holds_longer_items_and_finds_them()
    {
        EditedModel.Use(m => EditedModel.Field(m, "landingPage", "keywords").Remove("constraints"));
        await using var host = await EditedModel.StartAsync();
        var word = Text(4000);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject { ["keywords"] = new JsonArray(word, "b") }));
        var found = (await host.Query.GetJson($"entries?site=main&type=landingPage&where[keywords][contains]={word}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal([home], found["items"]!.AsArray().Select(i => (string?)i!["id"]));
    }

    [Fact]
    public async Task What_the_core_s_own_indexes_hold_of_a_typed_text_is_cut_or_bounded()
    {
        await using var host = await Hosts.StartAsync();
        // Titles, by their first 200 characters: of four bytes each here. The name is [Unique] as well, which has no index.
        var title = string.Concat(Enumerable.Range(0, 3000).Select(_ => char.ConvertFromUtf32(Random.Shared.Next(0x20000, 0x2a000))));
        await Entries.CreateAndPublishAsync(host, Create("author", new JsonObject { ["name"] = title }));

        // A redirect's address: a path's own limit.
        JsonObject Redirect(string from) => Create("redirect",
            new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com" } }, "main");
        await Entries.CreateAndPublishAsync(host, Redirect("/" + Text(2047)));
        (await PublishAsync(host, await Entries.CreateAsync(host, Redirect("/" + Text(2048))))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");

        // The key of a keyed singleton, which is written as it is created.
        JsonObject Panel(string key) => Create("panel", new JsonObject { ["key"] = key, ["heading"] = "Panel" }, "main");
        await Entries.CreateAndPublishAsync(host, Panel(Text(2048)));
        Refused(await host.Authoring.PostJson("entries", Panel(Text(2049))), "key", 2049);
    }

    [Fact]
    public async Task An_index_added_to_a_field_with_longer_values_is_refused_naming_the_entries()
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        await Entries.CreateAndPublishAsync(host, Author(Text(2048)));
        // Longer ones that aren't published don't count: publishing refuses them.
        await Entries.CreateAsync(host, Author(Text(4000)));
        var published = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            published.Add(await Entries.CreateAndPublishAsync(host, Author(Text(2049 + i))));
        }

        foreach (var renamed in new[] { false, true })
        {
            EditedModel.Use(m =>
            {
                Indexed(m);
                if (renamed)
                {
                    Rename(m, "author", "handle", "nick");
                }
            });
            var stopped = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync());
            Assert.Equal(5, published.Count(id => stopped.Message.Contains(id, StringComparison.Ordinal)));
            Assert.Contains(" and 2 more", stopped.Message, StringComparison.Ordinal);
            Assert.Contains(renamed ? "in 'nick'" : "in 'handle'", stopped.Message, StringComparison.Ordinal);
        }

        // Shortened on the host that runs, and the same model applies.
        foreach (var id in published)
        {
            (await Cs.PatchAsync(host, id, null, new JsonObject { ["handle"] = Text(2048) })).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, id)).Expect(HttpStatusCode.OK);
        }
        EditedModel.Use(Indexed);
        await using var next = await OnceMadeAsync(() => host.StartReplicaAsync());
        Assert.Equal(1, await CountIndexAsync(next));
    }

    [Fact]
    public async Task A_missing_index_that_values_are_too_long_for_is_refused_in_the_plan_with_its_entries()
    {
        EditedModel.Use(Indexed);
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Author("kari"));
        // A longer value from before there was a limit.
        await Database.ExecuteAsync(host, "DROP INDEX aronia.aronia_f_author_handle");
        await SetPublishedAsync(host, author, Text(4000));
        var step = Assert.Single((await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray())!;
        Assert.False((bool)step["supported"]!);
        Assert.Equal([author], JsonAssert.Strings(step["affected"]));
        (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.Contains(author, (await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync())).Message, StringComparison.Ordinal);

        // It can be mended there too.
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "ola" })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, author)).Expect(HttpStatusCode.OK);
        await OnceMadeAsync(async () =>
        {
            var applied = await host.Authoring.PostJson("schema/apply", new JsonObject());
            return applied.Status == HttpStatusCode.Conflict ? throw new InvalidOperationException((string?)applied.Json["detail"]) : applied.Expect(HttpStatusCode.OK);
        });
        Assert.Equal(1, await CountIndexAsync(host));
    }

    private static async Task SetPublishedAsync(AroniaTestHost host, string author, string handle)
    {
        foreach (var (table, column, path) in new[] { ("versions", "data", "{handle}"), ("published_documents", "doc", "{fields,handle}") })
        {
            await Database.ExecuteAsync(host, $"UPDATE aronia.{table} SET {column} = jsonb_set({column}, '{path}', to_jsonb($2::text)) WHERE entry_id = $1::uuid{(table == "versions" ? " AND locale = ''" : "")}",
                author, handle);
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public async Task An_index_waits_for_what_can_read_a_text_from_before_it_was_shortened(bool inAnotherDatabase, bool writes, bool waits)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Only Postgres indexes rows that were replaced; SQLite has no such limit.");
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Author(Text(4000)));
        await using var other = inAnotherDatabase ? await Hosts.StartAsync() : null;
        await using var reader = await TestDb.OpenAsync(other ?? host);
        await using (var open = await reader.BeginAsync())
        {
            // With a snapshot, as a backup has, or an id, as what writes has.
            await reader.ExecuteAsync("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ");
            await reader.ExecuteAsync(writes ? "SELECT pg_current_xact_id()" : "SELECT count(*) FROM pg_class");
            (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = "kari" })).Expect(HttpStatusCode.OK);
            (await PublishAsync(host, author)).Expect(HttpStatusCode.OK);
            EditedModel.Use(Indexed);
            if (!waits)
            {
                await using var beside = await OnceMadeAsync(() => host.StartReplicaAsync());
                Assert.Equal(1, await CountIndexAsync(beside));
                return;
            }
            var stopped = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync());
            Assert.Contains("'author.handle' can't be made yet", stopped.Message, StringComparison.Ordinal);
            await open.RollbackAsync(TestContext.Current.CancellationToken);
        }
        await using var next = await OnceMadeAsync(() => host.StartReplicaAsync());
        Assert.Equal(1, await CountIndexAsync(next));
    }

    /// <summary>What makes an index after a text was shortened, once no transaction from before that is open: the other tests' on the same server count too.</summary>
    private static async Task<T> OnceMadeAsync<T>(Func<Task<T>> make)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            try
            {
                return await make();
            }
            catch (Exception ex) when (ex is AroniaStartupException or InvalidOperationException && ex.Message.Contains("can't be made yet", StringComparison.Ordinal)
                && DateTimeOffset.UtcNow < until)
            {
                await Task.Delay(200, TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task A_type_isnt_made_a_keyed_singleton_by_a_key_that_is_too_long()
    {
        EditedModel.Use(m =>
        {
            SchemaPlanTests.Type(m, "panel").Remove("singleton");
            SchemaPlanTests.Type(m, "panel").Remove("singletonKey");
        });
        await using var host = await EditedModel.StartAsync();
        var panel = await Entries.CreateAndPublishAsync(host, Create("panel", new JsonObject { ["key"] = Text(2049), ["heading"] = "Panel" }, "main"));
        EditedModel.Use(_ => { });
        var stopped = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync());
        Assert.Contains(panel, stopped.Message, StringComparison.Ordinal);
        Assert.Contains("2048 bytes", stopped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_on_an_older_model_holds_a_field_to_the_newer_one_s_index()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "One process holds a SQLite file, so no older host runs beside a newer one.");
        await using var host = await AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var author = await Entries.CreateAsync(host, Author(Text(4000)));
        var longer = await Entries.CreateAsync(host, Author(Text(12_000)));
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", Indexed);
        // Before it has read the newer model, the index itself refuses.
        foreach (var entry in new[] { author, longer })
        {
            var problem = (await PublishAsync(host, entry)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
            Assert.Contains("at most 2048 bytes", (string?)problem["detail"], StringComparison.Ordinal);
        }
        await FollowAsync(host);
        Refused(await PublishAsync(host, author), "handle", 4000);
        (await Cs.PatchAsync(host, author, null, new JsonObject { ["handle"] = Text(2048) })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, author)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_very_long_client_name_can_still_write_and_its_event_is_listed()
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        var longClient = "client-" + Text(4000);
        var created = await host.Executor.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Fields = new JsonObject { ["slug"] = "long-client", ["heading"] = "Long client", ["publishedOn"] = "2027-03-01" },
        }, new ExecutionOptions(host.Actor with { Client = longClient }), TestContext.Current.CancellationToken);
        Assert.NotEqual(Guid.Empty, created.Entry.Id);
        var events = await host.Executor.ExecuteAsync(new ListEvents { Limit = 100 }, new ExecutionOptions(host.Actor), TestContext.Current.CancellationToken);
        Assert.Contains(events.Items, e => e.Type == "entry.created" && e.Actor.Client == longClient);

        // A client filter longer than the index's 200-character prefix still matches exactly.
        var shortClient = "client-" + Text(900);
        await host.Executor.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Fields = new JsonObject { ["slug"] = "longer-client", ["heading"] = "Longer client", ["publishedOn"] = "2027-03-01" },
        }, new ExecutionOptions(host.Actor with { Client = shortClient }), TestContext.Current.CancellationToken);
        var filtered = await host.Executor.ExecuteAsync(new ListEvents { Client = shortClient }, new ExecutionOptions(host.Actor), TestContext.Current.CancellationToken);
        Assert.All(filtered.Items, e => Assert.Equal(shortClient, e.Actor.Client));
        Assert.Contains(filtered.Items, e => e.Type == "entry.created");
    }

    private static Task<long> CountIndexAsync(AroniaTestHost host) => Database.ScalarAsync(host, TestDb.Either(
        "SELECT count(*) FROM pg_indexes WHERE schemaname = 'aronia' AND indexname = 'aronia_f_author_handle'",
        "SELECT count(*) FROM sqlite_schema WHERE name = 'aronia_f_author_handle'"));
}
