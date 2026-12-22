using System.Net;
using System.Text.Json.Nodes;
using Aronia.Core.Tests;
using Aronia.Operations.Changesets;
using Aronia.Schema;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// A field is renamed, and a later deploy adds a new one under the earlier key (#345): what was stored under the key before that is
/// the renamed field's, in what is served, drafted, restored and published again, and in the reference index, filters, sorts and search
/// (docs/spec/04-schema.md#reading-old-versions).
/// </summary>
public sealed class ReusedFieldKeyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A field of the test model's note, or of what a note holds: added, renamed and taken by another.</summary>
    private sealed record Place(string Where)
    {
        public const string Own = "own", Object = "object", List = "list", Component = "component", RichText = "richText";

        private bool Embedded => Where is Component or RichText;

        /// <summary>The model with these fields where they go; every one a reference to an author unless it is <paramref name="text"/>.</summary>
        public Action<JsonObject> Model(int version, params (string Key, string[] From, bool Required)[] fields) => m =>
        {
            JsonArray holder;
            switch (Where)
            {
                case Own:
                    holder = SchemaPlanTests.Type(m, "note")["fields"]!.AsArray();
                    break;
                case Object or List:
                    var plain = (Where == Object ? EditedModel.Field(m, "article", "seo") : EditedModel.Field(m, "landingPage", "links")).DeepClone().AsObject();
                    plain["localized"] = false;
                    SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(plain);
                    holder = m["objects"]!.AsArray().Single(o => (string?)o!["name"] == (Where == Object ? "SeoMeta" : "LinkItem"))!["fields"]!.AsArray();
                    break;
                default:
                    if (Where == RichText)
                    {
                        SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(EditedModel.Field(m, "landingPage", "content").DeepClone());
                    }
                    holder = SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray();
                    break;
            }
            foreach (var (key, from, required) in fields)
            {
                var field = EditedModel.Field(m, "article", "related").DeepClone().AsObject();
                (field["key"], field["localized"], field["targets"]) = (key, false, new JsonArray("author"));
                (field["required"], field["nullable"]) = (required, !required);
                if (from.Length > 0)
                {
                    field["renamedFrom"] = new JsonArray([.. from.Select(f => (JsonNode)f)]);
                }
                holder.Add((JsonNode)field);
            }
            // Never a model the database had before, which would be an older one.
            EditedModel.Field(m, "note", "tagline")["placeholder"] = $"Model {version}";
        };

        /// <summary>A note's fields with these values where they go.</summary>
        public JsonObject Holding(params (string Key, string? Value)[] values)
        {
            var fields = new JsonObject();
            foreach (var (key, value) in values)
            {
                fields[key] = value;
            }
            if (Where == Own)
            {
                return fields;
            }
            if (Where == Object)
            {
                return new() { ["seo"] = fields };
            }
            if (Where == List)
            {
                fields["label"] = "One";
                fields["target"] = new JsonObject { ["kind"] = "external", ["href"] = "https://example.com" };
                return new() { ["links"] = new JsonArray(new JsonObject { ["key"] = "a", ["fields"] = fields }) };
            }
            fields["headline"] = "One";
            return Where == Component
                ? new() { ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "a", ["fields"] = fields }) }
                : new()
                {
                    ["content"] = new JsonObject
                    {
                        ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["key"] = "a", ["componentType"] = "hero", ["fields"] = fields } }),
                    },
                };
        }

        /// <summary>The values where they go in a note's fields.</summary>
        public JsonObject In(JsonNode fields) => (Where switch
        {
            Own => fields,
            Object => fields["seo"],
            List => fields["links"]![0]!["fields"],
            Component => fields["sections"]![0]!["fields"],
            _ => fields["content"]!["content"]![0]!["attrs"]!["fields"],
        })!.AsObject();
    }

    private static async Task<string> AuthorAsync(AroniaTestHost host, string name) =>
        await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = name } });

    private static Task<string> NoteAsync(AroniaTestHost host, JsonObject fields)
    {
        fields["heading"] = "Note";
        return Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields });
    }

    private static string? Target(JsonNode? value) => value switch
    {
        null => null,
        JsonObject stub => (string?)(stub["id"] ?? stub["sys"]?["id"] ?? stub["ref"]),
        _ => (string?)value,
    };

    private static async Task<JsonObject> ServedAsync(AroniaTestHost host, string note) =>
        (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!.AsObject();

    private static async Task AssertServedAsync(AroniaTestHost host, Place place, string note, params (string Key, string? Value)[] expected)
    {
        var values = place.In(await ServedAsync(host, note));
        Assert.Equal(expected, expected.Select(e => (e.Key, Target(values[e.Key]))));
    }

    private static async Task AssertDraftedAsync(AroniaTestHost host, Place place, string note, string? changeset, params (string Key, string? Value)[] expected)
    {
        var values = place.In((await Cs.EntryAsync(host, note, changeset, "en"))["fields"]!);
        Assert.Equal(expected, expected.Select(e => (e.Key, Target(values[e.Key]))));
    }

    private static async Task EditAsync(AroniaTestHost host, string note, string tagline)
    {
        (await Cs.PatchAsync(host, note, null, new JsonObject { ["tagline"] = tagline })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>The paths of the published references to an entry.</summary>
    private static async Task<string[]> UsedAtAsync(AroniaTestHost host, string author) =>
        [.. (await host.Authoring.GetJson($"entries/{author}/references?published=true")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .Select(i => ((string)i!["path"]!).Split('.')[^1]).Order(StringComparer.Ordinal)];

    private static async Task<JsonArray> AppliedStepsAsync(AroniaTestHost host) =>
        JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray();

    private static async Task<string> FirstVersionAsync(AroniaTestHost host, string note) =>
        (string)(await host.Authoring.GetJson($"entries/{note}/versions?locale=invariant&kind=published")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()[^1]!["id"]!;

    public static TheoryData<string, bool> Places()
    {
        var data = new TheoryData<string, bool>();
        foreach (var where in new[] { Place.Own, Place.Object, Place.List, Place.Component, Place.RichText })
        {
            data.Add(where, true);
            data.Add(where, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Places))]
    public async Task What_was_stored_before_a_key_was_used_again_stays_the_renamed_fields(string where, bool required)
    {
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("by", [], required)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo, cy, di) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"), await AuthorAsync(first, "Cy"), await AuthorAsync(first, "Di"));
        var note = await NoteAsync(first, place.Holding(("by", ann)));
        // Drafts from before the rename: the shared one, and a changeset's.
        var drafted = await NoteAsync(first, place.Holding(("by", ann)));
        (await Cs.PatchAsync(first, drafted, null, place.Holding(("by", bo)))).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(first);
        (await Cs.PatchAsync(first, note, changeset, place.Holding(("by", cy)))).Expect(HttpStatusCode.OK);
        var published = await FirstVersionAsync(first, note);

        EditedModel.Use(place.Model(2, ("writer", ["by"], required)));
        await using var renamed = await first.RestartAsync();
        await AssertServedAsync(renamed, place, note, ("writer", ann));

        EditedModel.Use(place.Model(3, ("writer", ["by"], required), ("by", [], false)));
        await using var reused = await renamed.RestartAsync();
        var step = Assert.Single(await AppliedStepsAsync(reused), s => (string?)s!["kind"] == "addField" && (string?)s["field"] == "by")!;
        Assert.Contains("'by' was an earlier key of 'writer'", (string?)step["description"], StringComparison.Ordinal);
        await CheckAsync(reused);

        // The attribute goes, which has drafts and documents written again.
        EditedModel.Use(place.Model(4, ("writer", [], required), ("by", [], false)));
        await using var host = await reused.RestartAsync();
        await CheckAsync(host);

        // What is written now has both.
        (await Cs.PatchAsync(host, drafted, null, place.Holding(("by", di), ("writer", bo)))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{drafted}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, place, drafted, ("writer", bo), ("by", di));
        Assert.Equal(["by"], await UsedAtAsync(host, di));
        Assert.Equal(["writer"], await UsedAtAsync(host, bo));

        // Another field is edited and published: nothing is missing, and the value is kept.
        await EditAsync(host, note, "Edited");
        await AssertServedAsync(host, place, note, ("writer", ann), ("by", null));
        // The changeset's draft, from before the rename, publishes its own.
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, place, note, ("writer", cy), ("by", null));
        // And the version from before all of it is restored as it was.
        (await host.Authoring.PostJson($"entries/{note}/versions/{published}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        await AssertDraftedAsync(host, place, note, null, ("writer", ann), ("by", null));
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, place, note, ("writer", ann), ("by", null));

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, place, note, ("writer", ann), ("by", null));
            await AssertServedAsync(now, place, drafted, ("writer", ann), ("by", null));
            await AssertDraftedAsync(now, place, drafted, null, ("writer", bo), ("by", null));
            await AssertDraftedAsync(now, place, note, changeset, ("writer", cy), ("by", null));
            var changed = (await now.Authoring.GetJson($"entries/{drafted}?locale=en")).Expect(HttpStatusCode.OK).Json.ToJsonString();
            Assert.DoesNotContain("\"by\"]", changed, StringComparison.Ordinal);
            var version = (await now.Authoring.GetJson($"entries/{note}/versions/{published}")).Expect(HttpStatusCode.OK).Json["fields"]!;
            Assert.Equal((ann, null), (Target(place.In(version)["writer"]), Target(place.In(version)["by"])));
            var diff = Assert.Single((await now.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json["entries"]!.AsArray())!["parts"]!.ToJsonString();
            Assert.Contains("writer", diff, StringComparison.Ordinal);
            Assert.DoesNotMatch("\"by\"|[./]by\"", diff);
            // Where it is used, and what holds it.
            Assert.Equal(["writer", "writer"], await UsedAtAsync(now, ann));
            if (required)
            {
                (await now.Authoring.PostConfirmed($"entries/{ann}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
            }
        }
    }

    /// <summary>
    /// Renamed and used again in one deploy: nothing stored tells the values of the one from the other's, so both fields have them, in what
    /// is served, drafted and published again, and the plan says so.
    /// </summary>
    [Theory]
    [InlineData(Place.Own)]
    [InlineData(Place.Object)]
    [InlineData(Place.List)]
    [InlineData(Place.Component)]
    [InlineData(Place.RichText)]
    public async Task Renamed_and_used_again_at_once_both_fields_keep_the_values(string where)
    {
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("by", [], true)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"));
        var note = await NoteAsync(first, place.Holding(("by", ann)));
        (await Cs.PatchAsync(first, note, null, place.Holding(("by", bo)))).Expect(HttpStatusCode.OK);

        EditedModel.Use(place.Model(2, ("writer", ["by"], true), ("by", [], false)));
        await using var second = await first.RestartAsync();
        var step = Assert.Single(await AppliedStepsAsync(second), s => (string?)s!["kind"] == "addField" && (string?)s["field"] == "writer")!;
        Assert.Contains("deploy the rename first", (string?)step["description"], StringComparison.Ordinal);
        await CheckAsync(second);

        EditedModel.Use(place.Model(3, ("writer", [], true), ("by", [], false)));
        await using var host = await second.RestartAsync();
        await CheckAsync(host);
        // Its draft, from before, publishes with both too.
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, place, note, ("writer", bo), ("by", bo));

        // From now on they are two fields.
        (await Cs.PatchAsync(host, note, null, place.Holding(("writer", ann), ("by", null)))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, place, note, ("writer", ann), ("by", null));

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, place, note, ("writer", ann), ("by", ann));
            await AssertDraftedAsync(now, place, note, null, ("writer", bo), ("by", bo));
            Assert.Equal(["by", "writer"], await UsedAtAsync(now, ann));
        }
    }

    /// <summary>A changeset published before all of it is compared as it was, and environment sync sends what is read.</summary>
    [Theory]
    [InlineData(Place.Own)]
    [InlineData(Place.Object)]
    [InlineData(Place.List)]
    [InlineData(Place.Component)]
    [InlineData(Place.RichText)]
    public async Task Comparing_a_published_changeset_and_sync_read_it_as_the_renamed_fields_too(string where)
    {
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("by", [], true)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"));
        var note = await NoteAsync(first, place.Holding(("by", ann)));
        var changeset = await Cs.CreateAsync(first);
        (await Cs.PatchAsync(first, note, changeset, place.Holding(("by", bo)))).Expect(HttpStatusCode.OK);
        (await first.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        EditedModel.Use(place.Model(2, ("writer", ["by"], true)));
        await using var renamed = await first.RestartAsync();
        EditedModel.Use(place.Model(3, ("writer", [], true), ("by", [], false)));
        await using var host = await renamed.RestartAsync();

        foreach (var (side, author) in new[] { ("before", ann), ("after", bo) })
        {
            var token = await VersionOverlayTests.TokenAsync(host, changeset, side);
            var read = (await host.Query.GetJson($"entries/{note}?site=docs&locale=en", PreviewTests.With(token))).Expect(HttpStatusCode.OK).Json["fields"]!;
            Assert.Equal((author, null), (Target(place.In(read)["writer"]), Target(place.In(read)["by"])));
        }
        var item = Assert.Single((await host.Authoring.GetJson($"sync/changes?entries={note}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray())!;
        var sent = place.In(item["invariant"]!);
        Assert.Equal((bo, null), (Target(sent["writer"]), Target(sent["by"])));
    }

    /// <summary>A key used by one field after another: each version's value is of the field that had the key when it was written.</summary>
    [Theory]
    [InlineData(Place.Own)]
    [InlineData(Place.List)]
    [InlineData(Place.Component)]
    public async Task A_key_used_again_and_again_stays_each_fields_own_and_follows_their_renames(string where)
    {
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("by", [], false)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo, cy) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"), await AuthorAsync(first, "Cy"));
        var one = await NoteAsync(first, place.Holding(("by", ann)));
        EditedModel.Use(place.Model(2, ("writer", ["by"], false)));
        await using var second = await first.RestartAsync();
        EditedModel.Use(place.Model(3, ("writer", [], false), ("by", [], false)));
        await using var third = await second.RestartAsync();
        var two = await NoteAsync(third, place.Holding(("by", bo)));
        // The first field is renamed on, and the second away.
        EditedModel.Use(place.Model(4, ("author", ["writer"], false), ("editor", ["by"], false)));
        await using var fourth = await third.RestartAsync();
        await CheckAsync(fourth);
        EditedModel.Use(place.Model(5, ("author", [], false), ("editor", [], false), ("by", [], false)));
        await using var fifth = await fourth.RestartAsync();
        var three = await NoteAsync(fifth, place.Holding(("by", cy)));
        await CheckAsync(fifth);
        Assert.Equal(["author"], await UsedAtAsync(fifth, ann));
        Assert.Equal(["editor"], await UsedAtAsync(fifth, bo));
        await AssertServedAsync(fifth, place, three, ("author", null), ("editor", null), ("by", cy));

        // The third goes, and another field is renamed to the key: it has its own values, and none of theirs.
        EditedModel.Use(place.Model(6, ("author", [], false), ("editor", [], false)));
        await using var sixth = await fifth.RestartAsync(new Dictionary<string, string?> { ["Aronia:Schema:AllowDestructive"] = "true" });
        (await sixth.Authoring.PostConfirmed("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        EditedModel.Use(place.Model(7, ("author", [], false), ("by", ["editor"], false)));
        await using var host = await sixth.RestartAsync();
        await AssertServedAsync(host, place, one, ("author", ann), ("by", null));
        await AssertServedAsync(host, place, two, ("author", null), ("by", bo));
        await AssertServedAsync(host, place, three, ("author", null), ("by", null));
        foreach (var (note, author) in new[] { (one, ann), (two, bo) })
        {
            await EditAsync(host, note, "Edited");
        }
        await AssertServedAsync(host, place, one, ("author", ann), ("by", null));
        await AssertServedAsync(host, place, two, ("author", null), ("by", bo));

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, place, one, ("author", ann), ("editor", null));
            await AssertServedAsync(now, place, two, ("author", null), ("editor", bo));
        }
    }

    /// <summary>Filters, sorts and search read the documents, which have the value under the renamed field's key.</summary>
    [Fact]
    public async Task Filters_sorts_and_search_find_the_value_as_the_renamed_fields()
    {
        static void Texts(JsonObject m, params (string Key, string? From)[] fields)
        {
            foreach (var (key, from) in fields)
            {
                var field = EditedModel.Field(m, "note", "tagline").DeepClone().AsObject();
                (field["key"], field["filterable"], field["sortable"], field["searchable"]) = (key, true, true, "A");
                if (from is not null)
                {
                    field["renamedFrom"] = new JsonArray(from);
                }
                SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add((JsonNode)field);
            }
        }
        EditedModel.Use(m => Texts(m, ("nick", null)));
        await using var first = await EditedModel.StartAsync();
        var zebra = await NoteAsync(first, new() { ["nick"] = "Zebra" });
        var ape = await NoteAsync(first, new() { ["nick"] = "Ape" });
        EditedModel.Use(m => Texts(m, ("alias", "nick")));
        await using var second = await first.RestartAsync();
        EditedModel.Use(m => Texts(m, ("alias", "nick"), ("nick", null)));
        await using var third = await second.RestartAsync();
        await CheckAsync(third);
        EditedModel.Use(m => Texts(m, ("alias", null), ("nick", null)));
        await using var host = await third.RestartAsync();
        await CheckAsync(host);
        await EditAsync(host, zebra, "Edited");
        await CheckAsync(host);

        async Task CheckAsync(AroniaTestHost now)
        {
            async Task<string[]> IdsAsync(string query) =>
                [.. (await now.Query.GetJson($"entries?site=docs&locale=en&type=note&{query}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string)i!["id"]!)];
            Assert.Equal([ape, zebra], await IdsAsync("sort=alias"));
            Assert.Equal([zebra], await IdsAsync("where[alias]=Zebra"));
            Assert.Empty(await IdsAsync("where[nick]=Zebra"));
            await now.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
            Assert.Contains(zebra, (await now.Query.GetJson("search?site=docs&locale=en&q=Zebra")).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
        }
    }

    /// <summary>A component type is renamed and its key goes to a new type: components stored under the key are the renamed type's.</summary>
    [Fact]
    public async Task Components_stored_before_their_types_key_was_used_again_stay_the_renamed_types()
    {
        static void Model(JsonObject m, bool reused, bool attribute)
        {
            var old = SchemaPlanTests.Type(m, "hero").DeepClone();
            EditedModel.RenameType(m, "hero", "banner");
            if (!attribute)
            {
                SchemaPlanTests.Type(m, "banner").Remove("renamedFrom");
            }
            if (reused)
            {
                // Another type altogether, allowed beside the renamed one.
                old["fields"] = new JsonArray(EditedModel.Field(m, "note", "tagline").DeepClone());
                m["types"]!.AsArray().Add(old);
                foreach (var key in new[] { "sections", "blocks" })
                {
                    EditedModel.Field(m, "note", key)["components"]!.AsArray().Add("hero");
                }
            }
        }
        static JsonObject Hero(string field, string value) =>
            new() { ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "a", ["fields"] = new JsonObject { [field] = value } }) };

        EditedModel.Use(_ => { });
        await using var first = await EditedModel.StartAsync();
        var note = await NoteAsync(first, Hero("headline", "Ride"));
        var version = await FirstVersionAsync(first, note);
        EditedModel.Use(m => Model(m, reused: false, attribute: true));
        await using var second = await first.RestartAsync();
        EditedModel.Use(m => Model(m, reused: true, attribute: false));
        await using var host = await second.RestartAsync();
        await CheckAsync();
        await EditAsync(host, note, "Edited");
        await CheckAsync();
        var since = await NoteAsync(host, Hero("tagline", "New"));
        var added = (await ServedAsync(host, since))["sections"]![0]!;
        Assert.Equal(("hero", "New"), ((string?)added["type"], (string?)added["fields"]!["tagline"]));
        (await host.Authoring.PostJson($"entries/{note}/versions/{version}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        await CheckAsync();

        async Task CheckAsync()
        {
            var section = (await ServedAsync(host, note))["sections"]![0]!;
            Assert.Equal(("banner", "Ride"), ((string?)section["type"], (string?)section["fields"]!["headline"]));
        }
    }

    /// <summary>
    /// A database where a version of Aronia that didn't know this has used the key again: its history says nothing of it, documents have lost the
    /// value, and a draft has it under the earlier key. The next start puts it right, once.
    /// </summary>
    [Theory]
    [InlineData(Place.Own, false)]
    [InlineData(Place.Own, true)]
    [InlineData(Place.List, false)]
    [InlineData(Place.Component, false)]
    [InlineData(Place.Component, true)]
    public async Task A_database_that_lost_the_value_heals_when_a_host_starts(string where, bool withAChange)
    {
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("by", [], true)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"));
        var note = await NoteAsync(first, place.Holding(("by", ann)));
        (await Cs.PatchAsync(first, note, null, place.Holding(("by", bo)))).Expect(HttpStatusCode.OK);
        var stored = await Database.ScalarTextAsync(first, "SELECT data::text FROM aronia.drafts WHERE entry_id = $1::uuid AND locale = ''", note);
        first.Clock.Advance(TimeSpan.FromHours(1));
        EditedModel.Use(place.Model(2, ("writer", ["by"], true)));
        await using var second = await first.RestartAsync();
        EditedModel.Use(place.Model(3, ("writer", ["by"], true), ("by", [], false)));
        await using var third = await second.RestartAsync();
        // As the older version left it.
        await Database.ExecuteAsync(third, "UPDATE aronia.drafts SET data = $2::jsonb, changed_fields = $3 WHERE entry_id = $1::uuid AND locale = ''", note, stored!,
            where == Place.Own ? new[] { "by" } : [where == Place.List ? "links" : "sections"]);
        await RecordAsEarlierAsync(third);
        await Database.ExecuteAsync(third, "DELETE FROM aronia.reference_index WHERE to_entry_id = $1::uuid", ann);
        var document = JsonNode.Parse((await Database.ScalarTextAsync(third, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en'", note))!)!;
        place.In(document["fields"]!)["writer"] = null;
        await Database.ExecuteAsync(third, "UPDATE aronia.published_documents SET doc = $2::jsonb WHERE entry_id = $1::uuid AND locale = 'en'", note, document.ToJsonString());
        await AssertServedAsync(third, place, note, ("writer", null));

        if (withAChange)
        {
            EditedModel.Use(place.Model(4, ("writer", [], true), ("by", [], false)));
        }
        await using var healed = await third.RestartAsync();
        await CheckAsync(healed);
        var events = await Database.ScalarAsync(healed, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied'");
        await using var host = await healed.RestartAsync();
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied'"));
        await CheckAsync(host);
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, place, note, ("writer", bo), ("by", null));

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, place, note, ("writer", ann), ("by", null));
            await AssertDraftedAsync(now, place, note, null, ("writer", bo), ("by", null));
            Assert.Equal(["writer"], await UsedAtAsync(now, ann));
            (await now.Authoring.PostConfirmed($"entries/{ann}/unpublish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "referenced");
        }
    }

    /// <summary>The key history as a version of Aronia before #345 recorded it, whatever hosts have applied.</summary>
    internal static async Task RecordAsEarlierAsync(AroniaTestHost host)
    {
        var (history, applied) = (new SchemaHistoryData(), (ContentSchema?)null);
        var revisions = await Database.ScalarAsync(host, "SELECT max(number) FROM aronia.schema_revisions");
        for (var number = 1; number <= revisions; number++)
        {
            var model = ContentSchema.Parse((await Database.ScalarTextAsync(host, $"SELECT manifest::text FROM aronia.schema_revisions WHERE number = {number}"))!);
            history = HistoryBefore345.Fold(history, applied, model, number);
            var recorded = JsonNode.Parse(new SchemaHistory(history, new Dictionary<string, int>()).Serialize())!.AsObject();
            foreach (var later in new[] { "taken", "objectTaken", "typesTaken", "membersTaken", "objectMembersTaken" })
            {
                Assert.True(recorded.Remove(later, out var value) && value is null);
            }
            await Database.ExecuteAsync(host, $"UPDATE aronia.schema_revisions SET history = $1::jsonb WHERE number = {number}", recorded.ToJsonString());
            applied = model;
        }
    }

    /// <summary>
    /// A key that went round: a field is removed, another is renamed to its key and later away from it. A version of Aronia before #345 read what was
    /// published in between right, though the history it recorded says the key was pruned. It stays so, and nothing is written.
    /// </summary>
    [Theory]
    [InlineData(Place.Own)]
    [InlineData(Place.Component)]
    public async Task What_an_earlier_version_read_right_stays_as_it_was(string where)
    {
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("blurb", [], false), ("teaser", [], false)));
        await using var first = await EditedModel.StartAsync();
        var bo = await AuthorAsync(first, "Bo");
        EditedModel.Use(place.Model(2, ("blurb", [], false)));
        await using var second = await first.RestartAsync();
        EditedModel.Use(place.Model(3, ("teaser", ["blurb"], false)));
        await using var third = await second.RestartAsync();
        var note = await NoteAsync(third, place.Holding(("teaser", bo)));
        EditedModel.Use(place.Model(4, ("lede", ["teaser"], false)));
        await using var fourth = await third.RestartAsync();
        await AssertServedAsync(fourth, place, note, ("lede", bo));
        await RecordAsEarlierAsync(fourth);
        var projected = await ProjectedAtAsync(fourth, note);

        fourth.Clock.Advance(TimeSpan.FromHours(1));
        await using var host = await fourth.RestartAsync();

        await AssertServedAsync(host, place, note, ("lede", bo));
        Assert.Equal(projected, await ProjectedAtAsync(host, note));
        await EditAsync(host, note, "Published again");
        await AssertServedAsync(host, place, note, ("lede", bo));
    }

    private static Task<string?> ProjectedAtAsync(AroniaTestHost host, string note) =>
        Database.ScalarTextAsync(host, "SELECT doc -> 'sys' ->> 'updatedAt' FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en'", note);

    /// <summary>
    /// A draft written since the key went to another field, by a version of Aronia before #345: what is under the key may have been written as the new
    /// field's. It is the renamed field's only where the published version has the same value there, from before. Entries with nothing to put right aren't written.
    /// </summary>
    [Fact]
    public async Task A_draft_written_since_keeps_what_isnt_certain_to_be_the_renamed_fields()
    {
        var place = new Place(Place.Component);
        EditedModel.Use(place.Model(1, ("by", [], false)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"));
        // Empty, set since; another's, changed since; left as it was beside another change; and that with the renamed field emptied.
        var (empty, changed, kept, cleared, just, untouched) = (await NoteAsync(first, place.Holding()), await NoteAsync(first, place.Holding(("by", ann))), await NoteAsync(first, place.Holding(("by", ann))),
            await NoteAsync(first, place.Holding(("by", ann))), await NoteAsync(first, place.Holding()), await NoteAsync(first, place.Holding()));
        EditedModel.Use(place.Model(2, ("writer", ["by"], false)));
        await using var second = await first.RestartAsync();
        second.Clock.Advance(TimeSpan.FromHours(1));
        // Within what two hosts' clocks can differ.
        (await Cs.PatchAsync(second, just, null, new JsonObject { ["sections[k:a].headline"] = "Changed" })).Expect(HttpStatusCode.OK);
        second.Clock.Advance(TimeSpan.FromMinutes(2));
        EditedModel.Use(place.Model(3, ("writer", ["by"], false), ("by", [], false)));
        await using var third = await second.RestartAsync();
        third.Clock.Advance(TimeSpan.FromHours(1));
        foreach (var note in new[] { empty, changed, kept, cleared })
        {
            (await Cs.PatchAsync(third, note, null, new JsonObject { ["sections[k:a].headline"] = "Changed" })).Expect(HttpStatusCode.OK);
        }
        // As the earlier version writes a field in a component by its path: beside what was under the key, and without the field it isn't told of.
        foreach (var (note, by) in new[] { (empty, bo), (changed, bo), (kept, ann), (cleared, ann), (just, bo) })
        {
            var draft = JsonNode.Parse((await Database.ScalarTextAsync(third, "SELECT data::text FROM aronia.drafts WHERE entry_id = $1::uuid AND locale = ''", note))!)!;
            var fields = place.In(draft);
            fields.Remove("writer");
            if (note == cleared)
            {
                fields["writer"] = null;
            }
            fields["by"] = new JsonObject { ["id"] = by, ["type"] = "author" };
            await Database.ExecuteAsync(third, "UPDATE aronia.drafts SET data = $2::jsonb WHERE entry_id = $1::uuid AND locale = ''", note, draft.ToJsonString());
        }
        await RecordAsEarlierAsync(third);
        var projected = await ProjectedAtAsync(third, untouched);

        third.Clock.Advance(TimeSpan.FromHours(1));
        await using var host = await third.RestartAsync();

        await AssertDraftedAsync(host, place, empty, null, ("writer", null), ("by", bo));
        await AssertDraftedAsync(host, place, changed, null, ("writer", null), ("by", bo));
        await AssertDraftedAsync(host, place, kept, null, ("writer", ann), ("by", null));
        await AssertDraftedAsync(host, place, cleared, null, ("writer", null), ("by", ann));
        await AssertDraftedAsync(host, place, just, null, ("writer", null), ("by", bo));
        await AssertServedAsync(host, place, changed, ("writer", ann), ("by", null));
        Assert.Equal(projected, await ProjectedAtAsync(host, untouched));
        Assert.Equal(projected, await ProjectedAtAsync(host, empty));
        Assert.NotEqual(projected, await ProjectedAtAsync(host, kept));
    }

    /// <summary>
    /// A draft where only the new field was set, by a version of Aronia before #345, which stored the renamed one as empty beside it. The renamed field isn't
    /// changed, so it goes on showing what is published, and publishing the draft keeps it.
    /// </summary>
    [Fact]
    public async Task A_draft_that_only_sets_the_new_field_leaves_the_renamed_one_as_published()
    {
        var place = new Place(Place.Own);
        EditedModel.Use(place.Model(1, ("by", [], false)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"));
        var note = await NoteAsync(first, place.Holding(("by", ann)));
        EditedModel.Use(place.Model(2, ("writer", ["by"], false)));
        await using var second = await first.RestartAsync();
        EditedModel.Use(place.Model(3, ("writer", ["by"], false), ("by", [], false)));
        await using var third = await second.RestartAsync();
        third.Clock.Advance(TimeSpan.FromHours(1));
        (await Cs.PatchAsync(third, note, null, place.Holding(("by", bo)))).Expect(HttpStatusCode.OK);
        // The earlier version took what is published for the new field's.
        var draft = JsonNode.Parse((await Database.ScalarTextAsync(third, "SELECT data::text FROM aronia.drafts WHERE entry_id = $1::uuid AND locale = ''", note))!)!;
        draft["writer"] = null;
        await Database.ExecuteAsync(third, "UPDATE aronia.drafts SET data = $2::jsonb WHERE entry_id = $1::uuid AND locale = ''", note, draft.ToJsonString());
        await RecordAsEarlierAsync(third);

        third.Clock.Advance(TimeSpan.FromHours(1));
        await using var host = await third.RestartAsync();

        await AssertDraftedAsync(host, place, note, null, ("writer", ann), ("by", bo));
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, place, note, ("writer", ann), ("by", bo));
    }

    /// <summary>
    /// A field is renamed to the key another left, and a version of Aronia before #345 rewrote the drafts then: they have the later field's value under the key, though they were last
    /// edited before. It stays there, beside what the other field held or was emptied of, in the shared draft and in a changeset's.
    /// </summary>
    [Theory]
    [InlineData(Place.Own)]
    [InlineData(Place.Object)]
    [InlineData(Place.Component)]
    public async Task A_draft_rewritten_when_another_field_took_the_key_stays_as_it_was_read(string where)
    {
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("by", [], false), ("editor", [], false)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo, cy) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"), await AuthorAsync(first, "Cy"));
        var (kept, emptied) = (await NoteAsync(first, place.Holding(("by", ann), ("editor", ann))), await NoteAsync(first, place.Holding(("by", ann), ("editor", ann))));
        EditedModel.Use(place.Model(2, ("writer", ["by"], false), ("editor", [], false)));
        await using var second = await first.RestartAsync();
        second.Clock.Advance(TimeSpan.FromHours(1));
        var changeset = await Cs.CreateAsync(second);
        foreach (var layer in new[] { null, changeset })
        {
            (await Cs.PatchAsync(second, kept, layer, place.Holding(("writer", bo), ("editor", cy)))).Expect(HttpStatusCode.OK);
            (await Cs.PatchAsync(second, emptied, layer, place.Holding(("writer", null), ("editor", cy)))).Expect(HttpStatusCode.OK);
        }
        second.Clock.Advance(TimeSpan.FromHours(1));
        // The drafts are written again under the keys of this model, as they were by the earlier version, which kept the time of the last edit too.
        EditedModel.Use(place.Model(3, ("writer", [], false), ("by", ["editor"], false)));
        await using var third = await second.RestartAsync();
        await CheckAsync(third);
        await RecordAsEarlierAsync(third);

        third.Clock.Advance(TimeSpan.FromHours(1));
        await using var host = await third.RestartAsync();

        await CheckAsync(host);

        async Task CheckAsync(AroniaTestHost now)
        {
            foreach (var layer in new[] { null, changeset })
            {
                await AssertDraftedAsync(now, place, kept, layer, ("writer", bo), ("by", cy));
                await AssertDraftedAsync(now, place, emptied, layer, ("writer", null), ("by", cy));
            }
        }
    }

    /// <summary>
    /// During the deploy that uses the key again, a host on the model before it goes on: it carries what the new field holds, and its versions are
    /// read as what they are. One from before the rename has the key for another field, and stops.
    /// </summary>
    [Theory]
    [InlineData(Place.Own)]
    [InlineData(Place.Component)]
    public async Task Hosts_on_the_models_before_it_go_on_or_stop(string where)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, RunningHostTests.Skip);
        var place = new Place(where);
        EditedModel.Use(place.Model(1, ("by", [], false)));
        await using var first = await EditedModel.StartAsync();
        var (ann, bo, cy) = (await AuthorAsync(first, "Ann"), await AuthorAsync(first, "Bo"), await AuthorAsync(first, "Cy"));
        var before = await NoteAsync(first, place.Holding(("by", ann)));
        EditedModel.Use(place.Model(2, ("writer", ["by"], false)));
        await using var older = await first.StartReplicaAsync(new Dictionary<string, string?>());
        await RunningHostTests.FollowAsync(first);
        await AssertServedAsync(first, place, before, ("by", ann));
        Assert.Equal(HttpStatusCode.OK, await RunningHostTests.HealthAsync(first, "ready"));

        EditedModel.Use(place.Model(3, ("writer", ["by"], false), ("by", [], false)));
        await using var newer = await older.StartReplicaAsync(new Dictionary<string, string?>());
        await RunningHostTests.FollowAsync(first);
        await RunningHostTests.FollowAsync(older);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await RunningHostTests.HealthAsync(first, "ready"));
        (await Cs.PatchAsync(first, before, null, new JsonObject { ["tagline"] = "Stale" })).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");

        Assert.Equal(HttpStatusCode.OK, await RunningHostTests.HealthAsync(older, "ready"));
        var since = await NoteAsync(newer, place.Holding(("writer", bo), ("by", cy)));
        await AssertServedAsync(older, place, since, ("writer", bo));
        await AssertServedAsync(older, place, before, ("writer", ann));
        foreach (var note in new[] { before, since })
        {
            await EditAsync(older, note, "From the older host");
        }
        await AssertServedAsync(newer, place, since, ("writer", bo), ("by", cy));
        await AssertServedAsync(newer, place, before, ("writer", ann), ("by", null));
        // Its versions too, once read again.
        await EditAsync(newer, since, "From the newer host");
        await AssertServedAsync(newer, place, since, ("writer", bo), ("by", cy));
        await AssertServedAsync(older, place, since, ("writer", bo));
    }
}
