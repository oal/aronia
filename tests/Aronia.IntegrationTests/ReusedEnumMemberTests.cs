using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// An enum member is renamed, and a later deploy adds a new one under the earlier key (#352): what was stored under the key before that is the renamed
/// member's, wherever the value is, in what is served, drafted, restored and published again (docs/spec/04-schema.md#reading-old-versions).
/// </summary>
public sealed class ReusedEnumMemberTests
{
    /// <summary>A note with a mood of its own, a list of them, and one in an object, a component and a component in rich text, all of the enum <paramref name="places"/> when it isn't the one whose members change.</summary>
    private static Action<JsonObject> Model(int version, string[] members, string? quietFrom = null, string name = "Mood", string? places = null) => m =>
    {
        m["enums"]!.AsArray().Add(new JsonObject
        {
            ["name"] = name, ["values"] = new JsonArray([.. members.Select(v => (JsonNode)v)]),
            ["renamedFrom"] = quietFrom is null ? null : new JsonObject { ["quiet"] = new JsonArray(quietFrom) },
        });
        m["enums"]!.AsArray().Add(new JsonObject { ["name"] = "Pace", ["values"] = new JsonArray("calm", "quiet", "loud"), ["renamedFrom"] = null });
        places ??= name;
        var note = SchemaPlanTests.Type(m, "note")["fields"]!.AsArray();
        var own = Field("mood");
        own["filterable"] = true;
        note.Add(own);
        var moods = Field("moods");
        (moods["kind"], moods["enum"], moods["item"], moods["nullable"]) = ("list", null, new JsonObject { ["kind"] = "enum", ["enum"] = places }, false);
        note.Add(moods);
        var seo = EditedModel.Field(m, "article", "seo").DeepClone();
        seo["localized"] = false;
        note.Add(seo);
        note.Add(EditedModel.Field(m, "landingPage", "content").DeepClone());
        m["objects"]!.AsArray().Single(o => (string?)o!["name"] == "SeoMeta")!["fields"]!.AsArray().Add(Field("mood"));
        SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(Field("mood"));
        // Never a model the database had before, which would be an older one.
        EditedModel.Field(m, "note", "tagline")["placeholder"] = $"Model {version}";

        JsonNode Field(string key) => new JsonObject
        {
            ["key"] = key, ["kind"] = "enum", ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
            ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, ["enum"] = places,
        };
    };

    private static JsonObject Holding(string mood)
    {
        JsonObject Hero() => new() { ["headline"] = "One", ["mood"] = mood };
        return new()
        {
            ["mood"] = mood,
            ["moods"] = new JsonArray(mood, "loud"),
            ["seo"] = new JsonObject { ["mood"] = mood },
            ["sections"] = new JsonArray(new JsonObject { ["type"] = "hero", ["key"] = "a", ["fields"] = Hero() }),
            ["content"] = new JsonObject
            {
                ["type"] = "doc", ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject { ["type"] = "component", ["attrs"] = new JsonObject { ["key"] = "b", ["componentType"] = "hero", ["fields"] = Hero() } }),
            },
        };
    }

    private static void AssertMood(string expected, JsonNode fields) => Assert.Equal(
        $"{expected}, {expected} loud, {expected}, {expected}, {expected}",
        $"{fields["mood"]}, {string.Join(' ', fields["moods"]!.AsArray())}, {fields["seo"]!["mood"]}, {fields["sections"]![0]!["fields"]!["mood"]}, " +
            $"{fields["content"]!["content"]![0]!["attrs"]!["fields"]!["mood"]}");

    private static async Task<string> NoteAsync(AroniaTestHost host, string mood)
    {
        var fields = Holding(mood);
        fields["heading"] = "Note";
        return await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "note", ["locale"] = "en", ["fields"] = fields });
    }

    private static async Task AssertServedAsync(AroniaTestHost host, string note, string mood) =>
        AssertMood(mood, (await host.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!);

    private static async Task AssertDraftedAsync(AroniaTestHost host, string note, string? changeset, string mood) =>
        AssertMood(mood, (await Cs.EntryAsync(host, note, changeset, "en"))["fields"]!);

    private static async Task EditAsync(AroniaTestHost host, string note)
    {
        (await Cs.PatchAsync(host, note, null, new JsonObject { ["tagline"] = "Edited" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
    }

    private static async Task<string> FoundAsync(AroniaTestHost host, string mood) =>
        string.Join(' ', (await host.Query.GetJson($"entries?site=docs&type=note&locale=en&where[mood]={mood}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().Select(i => (string?)i!["id"]));

    [Theory]
    [InlineData("Mood")]
    // The enum's class is renamed after, in the deploy that removes the attribute.
    [InlineData("Feeling")]
    public async Task What_was_stored_before_a_members_key_was_used_again_stays_the_renamed_members(string later)
    {
        EditedModel.Use(Model(1, ["calm", "loud"]));
        await using var first = await EditedModel.StartAsync();
        var note = await NoteAsync(first, "calm");
        // Drafts from before the rename: the shared one, and a changeset's.
        var drafted = await NoteAsync(first, "loud");
        (await Cs.PatchAsync(first, drafted, null, Holding("calm"))).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(first);
        var inChangeset = await NoteAsync(first, "loud");
        (await Cs.PatchAsync(first, inChangeset, changeset, Holding("calm"))).Expect(HttpStatusCode.OK);
        var version = (string)(await first.Authoring.GetJson($"entries/{note}/versions?locale=invariant&kind=published")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;

        EditedModel.Use(Model(2, ["quiet", "loud"], "calm"));
        await using var renamed = await first.RestartAsync();
        await AssertServedAsync(renamed, note, "quiet");

        EditedModel.Use(Model(3, ["quiet", "loud", "calm"], "calm"));
        await using var reused = await renamed.RestartAsync();
        await CheckAsync(reused);
        EditedModel.Use(Model(4, ["quiet", "loud", "calm"], name: later));
        await using var host = await reused.RestartAsync();
        await CheckAsync(host);

        // What is written now is the new member's.
        var since = await NoteAsync(host, "calm");
        await AssertServedAsync(host, since, "calm");
        Assert.Equal(since, await FoundAsync(host, "calm"));
        Assert.Equal(note, await FoundAsync(host, "quiet"));
        // Another field is edited and published, and drafts from before are published.
        await EditAsync(host, note);
        await AssertServedAsync(host, note, "quiet");
        (await host.Authoring.PostJson($"entries/{drafted}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, drafted, "quiet");
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, inChangeset, "quiet");
        // And the version from before all of it is restored as it was.
        (await Cs.PatchAsync(host, note, null, Holding("calm"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/versions/{version}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        await AssertDraftedAsync(host, note, null, "quiet");

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, note, "quiet");
            await AssertDraftedAsync(now, note, null, "quiet");
            await AssertDraftedAsync(now, drafted, null, "quiet");
            await AssertDraftedAsync(now, inChangeset, changeset, "quiet");
            AssertMood("quiet", (await now.Authoring.GetJson($"entries/{note}/versions/{version}")).Expect(HttpStatusCode.OK).Json["fields"]!);
        }
    }

    /// <summary>
    /// A field moves from one enum to another after the key was used again: what it held is of the enum it had then, whether it comes to the one that used the key again or leaves it, and
    /// also where a version of Aronia before #345 applied it all.
    /// </summary>
    [Theory]
    [InlineData("Pace", "Mood", "calm", false)]
    [InlineData("Pace", "Mood", "calm", true)]
    [InlineData("Mood", "Pace", "quiet", false)]
    [InlineData("Mood", "Pace", "quiet", true)]
    public async Task What_a_field_held_before_it_moved_to_another_enum_is_of_the_one_it_had(string from, string to, string mood, bool upgraded)
    {
        EditedModel.Use(Model(1, ["calm", "loud"], places: from));
        await using var first = await EditedModel.StartAsync();
        var note = await NoteAsync(first, "calm");
        var drafted = await NoteAsync(first, "loud");
        (await Cs.PatchAsync(first, drafted, null, Holding("calm"))).Expect(HttpStatusCode.OK);
        EditedModel.Use(Model(2, ["quiet", "loud"], "calm", places: from));
        await using var renamed = await first.RestartAsync();
        EditedModel.Use(Model(3, ["quiet", "loud", "calm"], "calm", places: from));
        await using var reused = await renamed.RestartAsync();
        EditedModel.Use(Model(4, ["quiet", "loud", "calm"], "calm", places: to));
        await using var moved = await reused.RestartAsync();
        await CheckAsync(moved);
        if (upgraded)
        {
            await ReusedFieldKeyTests.RecordAsEarlierAsync(moved);
        }
        await using var host = await moved.RestartAsync();
        await CheckAsync(host);

        await EditAsync(host, note);
        await AssertServedAsync(host, note, mood);
        (await host.Authoring.PostJson($"entries/{drafted}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, drafted, mood);

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, note, mood);
            await AssertDraftedAsync(now, note, null, mood);
            await AssertDraftedAsync(now, drafted, null, mood);
        }
    }

    /// <summary>
    /// A field moves to an enum that once renamed a member whose key the field still holds, with the attribute gone (#402): the key is a removed member's, in what is served, drafted,
    /// found and refused when it is published again, also where a version of Aronia before #345 applied it all.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_a_field_held_before_it_moved_is_not_read_by_the_other_enums_earlier_renames(bool upgraded)
    {
        EditedModel.Use(Model(1, ["calm", "loud"], places: "Pace"));
        await using var first = await EditedModel.StartAsync();
        var note = await NoteAsync(first, "calm");
        var drafted = await NoteAsync(first, "loud");
        (await Cs.PatchAsync(first, drafted, null, Holding("calm"))).Expect(HttpStatusCode.OK);
        EditedModel.Use(Model(2, ["quiet", "loud"], "calm", places: "Pace"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(3, ["quiet", "loud"], places: "Pace"));
        await using var third = await second.RestartAsync();
        EditedModel.Use(Model(4, ["quiet", "loud"], places: "Mood"));
        await using var moved = await third.RestartAsync();
        if (upgraded)
        {
            await ReusedFieldKeyTests.RecordAsEarlierAsync(moved);
            // A document the older version projected again after the move.
            var document = (await Database.ScalarTextAsync(moved, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en'", note))!;
            await Database.ExecuteAsync(moved, "UPDATE aronia.published_documents SET doc = $2::jsonb WHERE entry_id = $1::uuid AND locale = 'en'", note, document.Replace("\"calm\"", "\"quiet\"", StringComparison.Ordinal));
            await AssertServedAsync(moved, note, "quiet");
        }
        else
        {
            await CheckAsync(moved);
        }
        await using var host = await moved.RestartAsync();
        await CheckAsync(host);

        // Another field is edited: publishing asks for a member the enum has, as for any that was removed, and stores none of its own accord.
        (await Cs.PatchAsync(host, note, null, new JsonObject { ["tagline"] = "Edited" })).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.UnprocessableEntity).Json;
        Assert.Contains("'mood' is 'calm', which isn't one of: quiet, loud", (string?)refused["detail"], StringComparison.Ordinal);
        await CheckAsync(host);
        (await Cs.PatchAsync(host, note, null, Holding("loud"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{note}/publish")).Expect(HttpStatusCode.OK);
        await AssertServedAsync(host, note, "loud");

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, note, "calm");
            await AssertDraftedAsync(now, note, null, "calm");
            await AssertDraftedAsync(now, drafted, null, "calm");
            Assert.Equal("", await FoundAsync(now, "quiet"));
        }
    }

    /// <summary>
    /// A database where a version of Aronia before #345 has used the key again: the first start reads published versions as what they were written as, and leaves drafts
    /// alone, which don't say.
    /// </summary>
    [Fact]
    public async Task What_an_earlier_version_misread_is_put_right_where_it_is_published_and_left_in_drafts()
    {
        EditedModel.Use(Model(1, ["calm", "loud"]));
        await using var first = await EditedModel.StartAsync();
        var note = await NoteAsync(first, "calm");
        var drafted = await NoteAsync(first, "loud");
        (await Cs.PatchAsync(first, drafted, null, Holding("calm"))).Expect(HttpStatusCode.OK);
        var stored = await Database.ScalarTextAsync(first, "SELECT data::text FROM aronia.drafts WHERE entry_id = $1::uuid AND locale = ''", drafted);
        EditedModel.Use(Model(2, ["quiet", "loud"], "calm"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Model(3, ["quiet", "loud", "calm"], "calm"));
        await using var third = await second.RestartAsync();
        var since = await NoteAsync(third, "calm");
        // As the older version left it: its history, the draft, and a document it projected again.
        await ReusedFieldKeyTests.RecordAsEarlierAsync(third);
        await Database.ExecuteAsync(third, "UPDATE aronia.drafts SET data = $2::jsonb WHERE entry_id = $1::uuid AND locale = ''", drafted, stored!);
        var document = (await Database.ScalarTextAsync(third, "SELECT doc::text FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'en'", note))!;
        await Database.ExecuteAsync(third, "UPDATE aronia.published_documents SET doc = $2::jsonb WHERE entry_id = $1::uuid AND locale = 'en'", note, document.Replace("\"quiet\"", "\"calm\"", StringComparison.Ordinal));
        await AssertServedAsync(third, note, "calm");

        await using var healed = await third.RestartAsync();
        await CheckAsync(healed);
        var events = await Database.ScalarAsync(healed, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied'");
        await using var host = await healed.RestartAsync();
        Assert.Equal(events, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'schema.applied'"));
        await CheckAsync(host);
        await EditAsync(host, note);
        await AssertServedAsync(host, note, "quiet");

        async Task CheckAsync(AroniaTestHost now)
        {
            await AssertServedAsync(now, note, "quiet");
            await AssertServedAsync(now, since, "calm");
            await AssertDraftedAsync(now, drafted, null, "calm");
        }
    }

    /// <summary>
    /// Two plain object classes that become one, where only one's member key has been used again: refused while the other has values stored that would be read by it, also when
    /// they are under an earlier key of the field.
    /// </summary>
    [Theory]
    [InlineData("mood")]
    [InlineData("tone")]
    public async Task Classes_that_become_one_are_refused_while_a_stored_value_would_be_misread(string key)
    {
        EditedModel.Use(Two(1, ["calm", "loud"], renamed: false, key));
        await using var first = await EditedModel.StartAsync();
        var note = await Entries.CreateAndPublishAsync(first, new JsonObject
        {
            ["type"] = "note", ["locale"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Note", ["link"] = new JsonObject { ["mood"] = "calm" }, ["card"] = new JsonObject { [key] = "calm" } },
        });
        EditedModel.Use(Two(2, ["quiet", "loud"], renamed: true, "mood", key));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Two(3, ["quiet", "loud", "calm"], renamed: true, "mood", key));
        await using var third = await second.RestartAsync();
        var fields = (await third.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("quiet", "calm"), ((string?)fields["link"]!["mood"], (string?)fields["card"]!["mood"]));

        EditedModel.Use(m =>
        {
            Objects(m, ["quiet", "loud", "calm"], renamed: false, ("Nav", [Enum("mood", "Mood", "tone")]));
            Holders(m, 4, "Nav", "Nav");
        });
        var error = await Assert.ThrowsAnyAsync<Exception>(() => third.RestartAsync());
        Assert.Contains("would read values stored under it in 'Card.mood' as 'quiet'", error.ToString(), StringComparison.Ordinal);

        static Action<JsonObject> Two(int version, string[] members, bool renamed, string cardKey, string? from = null) => m =>
        {
            Objects(m, members, renamed, ("Link", [Enum("mood", "Mood")]), ("Card", [Enum(cardKey, "Pace", from == cardKey ? null : from)]));
            Holders(m, version, "Link", "Card");
        };
    }

    /// <summary>
    /// A field that came to an enum after it had renamed a member is in a class that becomes one with another, whose field was always of the enum (#402): the renamed member's values stay
    /// that one's, and the plan is refused only while the other class has the key itself stored, also as an item of a list, until the model says that it is the same member.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Classes_become_one_where_a_member_key_only_one_of_them_knows_is_stored_in_that_one(bool inBoth)
    {
        static JsonNode List(string key, string name)
        {
            var field = Of(key, "enum", name);
            (field["kind"], field["enum"], field["item"], field["nullable"]) = ("list", null, new JsonObject { ["kind"] = "enum", ["enum"] = name }, false);
            return field;
        }
        static Action<JsonObject> Two(int version, string[] members, bool renamed, string card) => m =>
        {
            Objects(m, members, renamed, ("Link", [Enum("mood", "Mood"), List("moods", "Mood")]), ("Card", [Enum("mood", card), List("moods", card)]));
            Holders(m, version, "Link", "Card");
        };
        static Action<JsonObject> One(bool renamed) => m =>
        {
            Objects(m, ["quiet", "loud"], renamed, ("Nav", [Enum("mood", "Mood"), List("moods", "Mood")]));
            Holders(m, 5, "Nav", "Nav");
        };
        EditedModel.Use(Two(1, ["calm", "loud"], renamed: false, "Pace"));
        await using var first = await EditedModel.StartAsync();
        var note = await Entries.CreateAndPublishAsync(first, new JsonObject
        {
            ["type"] = "note", ["locale"] = "en",
            ["fields"] = new JsonObject
            {
                ["heading"] = "Note",
                ["link"] = new JsonObject { ["mood"] = "calm", ["moods"] = new JsonArray("loud", "calm") },
                ["card"] = new JsonObject { ["mood"] = "quiet", ["moods"] = inBoth ? new JsonArray("quiet", "calm") : new JsonArray("quiet") },
            },
        });
        EditedModel.Use(Two(2, ["quiet", "loud"], renamed: true, "Pace"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Two(3, ["quiet", "loud"], renamed: false, "Pace"));
        await using var third = await second.RestartAsync();
        EditedModel.Use(Two(4, ["quiet", "loud"], renamed: false, "Mood"));
        await using var moved = await third.RestartAsync();
        await AssertHeldAsync(moved, inBoth ? "quiet calm" : "quiet");

        EditedModel.Use(One(renamed: false));
        if (inBoth)
        {
            var error = (await Assert.ThrowsAnyAsync<Exception>(() => moved.RestartAsync())).ToString();
            Assert.Contains("would read values stored under it in 'Card.moods' as 'quiet'", error, StringComparison.Ordinal);
            Assert.Contains("put [RenamedFrom(\"calm\")] back on 'quiet'", error, StringComparison.Ordinal);
            Assert.DoesNotContain("'Card.mood'", error, StringComparison.Ordinal);
            EditedModel.Use(One(renamed: true));
        }
        await using var host = await moved.RestartAsync();
        await AssertHeldAsync(host, inBoth ? "quiet quiet" : "quiet");
        await EditAsync(host, note);
        await AssertHeldAsync(host, inBoth ? "quiet quiet" : "quiet");

        async Task AssertHeldAsync(AroniaTestHost now, string card)
        {
            var fields = (await now.Query.GetJson($"entries/{note}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
            Assert.Equal(("quiet: loud quiet", $"quiet: {card}"), (Held(fields["link"]!), Held(fields["card"]!)));
        }

        static string Held(JsonNode value) => $"{value["mood"]}: {string.Join(' ', value["moods"]!.AsArray())}";
    }

    /// <summary>
    /// A plan projects a type with computed values again while an entry holds a member that is gone (#407): it is no value where they are computed from it, and served as it is stored until
    /// the entry is published again, which asks for a member the enum has. Also at the first start on a database that a version of Aronia before #345 applied it all to (#402).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Computed_values_are_projected_again_where_an_entry_holds_a_member_that_is_gone(bool upgraded)
    {
        // The page's fields are of an enum of their own; the other one has had its key and renamed it.
        static Action<JsonObject> Page(int version, string[] members, bool renamed, string of) => m =>
        {
            var status = m["enums"]!.AsArray().Single(e => (string?)e!["name"] == "PageStatus")!;
            (status["values"], status["renamedFrom"]) = (new JsonArray([.. members.Select(v => (JsonNode)v)]), renamed ? new JsonObject { ["inReview"] = new JsonArray("calm") } : null);
            m["enums"]!.AsArray().Add(new JsonObject { ["name"] = "Pace", ["values"] = new JsonArray("draft", "calm", "published"), ["renamedFrom"] = null });
            EditedModel.Field(m, "landingPage", "status")["enum"] = of;
            EditedModel.Field(m, "landingPage", "history")["item"]!["enum"] = of;
            EditedModel.Field(m, "landingPage", "tagline")["placeholder"] = $"Model {version}";
        };
        string[] now = ["draft", "inReview", "published"];
        EditedModel.Use(Page(1, ["draft", "calm", "published"], renamed: false, "Pace"));
        await using var first = await EditedModel.StartAsync();
        var page = await Entries.CreateAndPublishAsync(first, new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["locale"] = "en", ["fields"] = new JsonObject { ["slug"] = "home", ["heading"] = "Home", ["publishedOn"] = "2026-01-01", ["history"] = new JsonArray("draft") },
        });
        // Stored by hand: the C# enum never had the member.
        await Database.ExecuteAsync(first, "UPDATE aronia.versions SET data = jsonb_set(jsonb_set(data, '{status}', '\"calm\"'), '{history}', '[\"calm\", \"draft\"]') WHERE entry_id = $1::uuid AND locale = ''", page);
        EditedModel.Use(Page(2, now, renamed: true, "Pace"));
        await using var second = await first.RestartAsync();
        EditedModel.Use(Page(3, now, renamed: false, "Pace"));
        await using var third = await second.RestartAsync();
        EditedModel.Use(Page(4, now, renamed: false, "PageStatus"));
        await using var moved = await third.RestartAsync();
        if (upgraded)
        {
            await ReusedFieldKeyTests.RecordAsEarlierAsync(moved);
        }
        else
        {
            EditedModel.Use(m =>
            {
                Page(5, now, renamed: false, "PageStatus")(m);
                // One value less, so the type's documents are projected again.
                var computed = SchemaPlanTests.Type(m, "landingPage")["computed"]!.AsArray();
                computed.Remove(computed.Single(c => (string?)c!["key"] == "words"));
            });
        }
        await using var host = await moved.RestartAsync();
        var fields = (await host.Query.GetJson($"entries/{page}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal(("HOME", "calm", "calm draft"), ((string?)fields["headingUpper"], (string?)fields["status"], string.Join(' ', fields["history"]!.AsArray())));

        (await Cs.PatchAsync(host, page, null, new JsonObject { ["tagline"] = "Edited" })).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.UnprocessableEntity).Json;
        Assert.Contains("'status' is 'calm', which isn't one of: draft, inReview, published", (string?)refused["detail"], StringComparison.Ordinal);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["status"] = "published", ["history"] = new JsonArray() })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>A getter that fails on what a published entry no longer has doesn't stop the host: its type's computed values are null until the entry is published again (#407).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Computed_values_that_cant_be_projected_again_are_null_where_the_model_refuses_the_entrys_values(bool retired)
    {
        EditedModel.Use(m =>
        {
            var heading = EditedModel.Field(m, "landingPage", "heading");
            (heading["required"], heading["nullable"]) = (false, true);
            SchemaPlanTests.Type(m, "landingPage")["computed"] = new JsonArray();
        });
        await using var older = await EditedModel.StartAsync();
        var page = await Entries.CreateAndPublishAsync(older, new JsonObject
        {
            ["type"] = "landingPage", ["site"] = "main", ["locale"] = "en", ["fields"] = new JsonObject { ["slug"] = "home", ["publishedOn"] = "2026-01-01" },
        });

        // What is missing in a retired field is no fault of the entry's, but can't be read either.
        EditedModel.Use(m =>
        {
            if (retired)
            {
                EditedModel.Field(m, "landingPage", "heading")["retired"] = true;
            }
        });
        await using var host = await older.RestartAsync();
        var fields = (await host.Query.GetJson($"entries/{page}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Null(fields["headingUpper"]);
        if (retired)
        {
            (await Cs.PatchAsync(host, page, null, new JsonObject { ["tagline"] = "Again" })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
            return;
        }
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["heading"] = "Home" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        fields = (await host.Query.GetJson($"entries/{page}?site=main&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal("HOME", (string?)fields["headingUpper"]);
    }

    private static void Objects(JsonObject m, string[] members, bool renamed, params (string Name, JsonNode[] Fields)[] objects)
    {
        m["enums"]!.AsArray().Add(new JsonObject
        {
            ["name"] = "Mood", ["values"] = new JsonArray([.. members.Select(v => (JsonNode)v)]), ["renamedFrom"] = renamed ? new JsonObject { ["quiet"] = new JsonArray("calm") } : null,
        });
        m["enums"]!.AsArray().Add(new JsonObject { ["name"] = "Pace", ["values"] = new JsonArray("calm", "quiet"), ["renamedFrom"] = null });
        foreach (var (name, fields) in objects)
        {
            m["objects"]!.AsArray().Add(new JsonObject { ["name"] = name, ["fields"] = new JsonArray(fields) });
        }
    }

    private static void Holders(JsonObject m, int version, string link, string card)
    {
        var fields = SchemaPlanTests.Type(m, "note")["fields"]!.AsArray();
        fields.Add(Of("link", "object", link));
        fields.Add(Of("card", "object", card));
        EditedModel.Field(m, "note", "tagline")["placeholder"] = $"Model {version}";
    }

    private static JsonNode Enum(string key, string name, string? from = null)
    {
        var field = Of(key, "enum", name);
        if (from is not null)
        {
            field["renamedFrom"] = new JsonArray(from);
        }
        return field;
    }

    private static JsonNode Of(string key, string kind, string name) => new JsonObject
    {
        ["key"] = key, ["kind"] = kind, ["format"] = null, ["required"] = false, ["nullable"] = true, ["localized"] = false,
        ["default"] = null, ["constraints"] = new JsonObject(), ["builtIn"] = false, [kind] = name,
    };
}
