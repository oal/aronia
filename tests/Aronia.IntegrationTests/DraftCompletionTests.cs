using System.Net;
using System.Text.Json.Nodes;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// A write that touches more than one part takes one revision, writes each part's row and draft, emits each part's
/// events in order, and projects the layer once.
/// </summary>
public sealed class DraftCompletionTests
{
    private static JsonObject Input(string key, string label, string? name) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject { ["label"] = label, ["name"] = name },
    };

    private static async Task<List<(string Type, string? Changeset, JsonObject Payload)>> EventsAsync(AroniaTestHost host, Guid entry)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(
            "SELECT type, changeset_id::text, payload::text FROM aronia.events WHERE entry_id = $1 ORDER BY position", entry);
        await using var reader = await command.ExecuteReaderAsync();
        var events = new List<(string Type, string? Changeset, JsonObject Payload)>();
        while (await reader.ReadAsync())
        {
            events.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), JsonNode.Parse(reader.GetString(2))!.AsObject()));
        }
        return events;
    }

    private static async Task<List<JsonObject>> DraftSavedEventsAsync(AroniaTestHost host, Guid entry, long revision)
    {
        var events = await EventsAsync(host, entry);
        return [.. events.Where(e => e.Type == "entry.draftSaved" && (long)e.Payload["revision"]! == revision).Select(e => e.Payload)];
    }
    [Fact]
    public async Task Updating_the_invariant_and_locale_parts_takes_one_revision_and_emits_each_parts_fields_in_order()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "First bio"));

        var written = (await host.Authoring.PatchJson($"entries/{author}", new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["email"] = "kari@example.com", ["bio"] = "Second bio" },
        })).Expect(HttpStatusCode.OK).Json;
        var revision = (long)written["entry"]!["sys"]!["revision"]!;
        Assert.Equal(revision, (long)written["draft"]!["revision"]!);

        var events = await DraftSavedEventsAsync(host, Guid.Parse(author), revision);
        Assert.Equal(2, events.Count);
        Assert.Null(events[0]["locale"]);
        Assert.Equal(revision, (long)events[0]["revision"]!);
        Assert.Equal(["email"], JsonAssert.Strings(events[0]["fields"]));
        Assert.Equal("en", (string?)events[1]["locale"]);
        Assert.Equal(revision, (long)events[1]["revision"]!);
        Assert.Equal(["bio"], JsonAssert.Strings(events[1]["fields"]));

        Assert.Equal(revision, await Database.ScalarAsync(host, "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(author)));
        Assert.Equal(revision, await Database.ScalarAsync(host, "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = 'en'", Guid.Parse(author)));
        var invariantFields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(author)))!)!.AsObject();
        Assert.Equal(revision, (long)invariantFields["email"]!);
        Assert.False(invariantFields.ContainsKey("bio"));
        var variantFields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.parts WHERE entry_id = $1 AND locale = 'en'", Guid.Parse(author)))!)!.AsObject();
        Assert.Equal(revision, (long)variantFields["bio"]!);
        Assert.False(variantFields.ContainsKey("email"));
        Assert.Equal(2, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL AND revision = $2", Guid.Parse(author), revision));
    }

    [Fact]
    public async Task Adding_a_locale_emits_variant_created_before_draft_saved_with_the_new_parts_field_revisions()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));

        var added = (await host.Authoring.PostJson($"entries/{author}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = new JsonObject { ["bio"] = "Biografi" },
        })).Expect(HttpStatusCode.Created).Json;
        var revision = (long)added["entry"]!["sys"]!["revision"]!;
        Assert.Equal(revision, (long)added["draft"]!["revision"]!);
        Assert.Equal(["bio"], JsonAssert.Strings(added["draft"]!["changedFields"]));

        var events = await EventsAsync(host, Guid.Parse(author));
        var order = events.Where(e => e.Type == "entry.variantCreated"
            || (e.Type == "entry.draftSaved" && (long)e.Payload["revision"]! == revision)).Select(e => e.Type).ToList();
        Assert.Equal(["entry.variantCreated", "entry.draftSaved"], order);
        var variant = events.Single(e => e.Type == "entry.variantCreated").Payload;
        Assert.Equal("nb", (string?)variant["locale"]);
        Assert.Null((string?)variant["from"]);

        Assert.Equal(revision, await Database.ScalarAsync(host, "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(author)));
        var fields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(author)))!)!.AsObject();
        Assert.Equal(revision, (long)fields["bio"]!);
    }

    [Fact]
    public async Task Resolving_conflicts_on_both_parts_takes_one_revision_and_saves_each_part_with_its_resolved_fields()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
        var changeset = await Cs.CreateAsync(host, "Conflicting");
        (await Cs.PatchAsync(host, author, changeset, new JsonObject
        {
            ["email"] = "mine@example.com",
            ["bio"] = "Mine bio",
        }, "en")).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, author, null, new JsonObject
        {
            ["email"] = "theirs@example.com",
            ["bio"] = "Theirs bio",
        }, "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var before = await Cs.EntryAsync(host, author, changeset, "en");
        var conflictFields = before["sys"]!["conflicts"]!.AsArray().Select(m => (string?)m!["field"]).Order().ToList();
        Assert.Equal(["bio", "email"], conflictFields);
        var beforeRevision = await Database.ScalarAsync(host, "SELECT revision FROM aronia.entries WHERE id = $1", Guid.Parse(author));
        var beforeVariantFields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'en'",
            Guid.Parse(author), Guid.Parse(changeset)))!)!.AsObject();

        var resolved = (await host.Authoring.PostJson($"entries/{author}/conflicts", new JsonObject
        {
            ["changeset"] = changeset,
            ["locale"] = "en",
            ["resolutions"] = new JsonArray(
                new JsonObject { ["field"] = "email", ["take"] = "theirs" },
                new JsonObject { ["field"] = "bio", ["take"] = "mine" }),
        })).Expect(HttpStatusCode.OK).Json;
        var revision = (long)resolved["entry"]!["sys"]!["revision"]!;
        Assert.Equal(beforeRevision + 1, revision);
        Assert.Equal(revision, (long)resolved["draft"]!["revision"]!);
        Assert.Empty(resolved["draft"]!["conflicts"]!.AsArray());
        Assert.Equal(["bio"], JsonAssert.Strings(resolved["draft"]!["changedFields"]));

        var events = await DraftSavedEventsAsync(host, Guid.Parse(author), revision);
        Assert.Equal(2, events.Count);
        Assert.Null(events[0]["locale"]);
        Assert.Equal(["email"], JsonAssert.Strings(events[0]["fields"]));
        Assert.Equal("en", (string?)events[1]["locale"]);
        Assert.Equal(["bio"], JsonAssert.Strings(events[1]["fields"]));

        var invariantFields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = ''",
            Guid.Parse(author), Guid.Parse(changeset)))!)!.AsObject();
        Assert.Equal(revision, (long)invariantFields["email"]!);
        var variantFields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'en'",
            Guid.Parse(author), Guid.Parse(changeset)))!)!.AsObject();
        Assert.Equal(beforeVariantFields["bio"]!.GetValue<long>(), variantFields["bio"]!.GetValue<long>());
        Assert.Equal(2, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND revision = $3", Guid.Parse(author), Guid.Parse(changeset), revision));
    }

    [Fact]
    public async Task Updating_a_new_shared_variant_records_its_row_revisions_and_emits_variant_created_before_draft_saved()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
        var before = (await host.Authoring.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json;
        var beforeRevision = (long)before["sys"]!["revision"]!;

        var written = (await host.Authoring.PatchJson($"entries/{author}", new JsonObject
        {
            ["locale"] = "nb",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["bio"] = "Biografi" },
        })).Expect(HttpStatusCode.OK).Json;
        var revision = (long)written["entry"]!["sys"]!["revision"]!;
        Assert.True(revision > beforeRevision);
        Assert.Equal(revision, (long)written["draft"]!["revision"]!);
        Assert.Contains("nb", JsonAssert.Strings(written["entry"]!["sys"]!["locales"]));

        var events = await EventsAsync(host, Guid.Parse(author));
        var order = events.Where(e => e.Type == "entry.variantCreated"
            || (e.Type == "entry.draftSaved" && (long)e.Payload["revision"]! == revision)).Select(e => e.Type).ToList();
        Assert.Equal(["entry.variantCreated", "entry.draftSaved"], order);
        var variant = events.Single(e => e.Type == "entry.variantCreated").Payload;
        Assert.Equal("nb", (string?)variant["locale"]);
        Assert.Null((string?)variant["from"]);

        Assert.Equal(revision, await Database.ScalarAsync(host,
            "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(author)));
        var fields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(author)))!)!.AsObject();
        Assert.Equal(revision, (long)fields["bio"]!);

        // The row's field revision makes a patch from before the new variant a field conflict.
        var stale = (await host.Authoring.PatchJson($"entries/{author}", new JsonObject
        {
            ["locale"] = "nb",
            ["target"] = "shared",
            ["baseRevision"] = beforeRevision,
            ["set"] = new JsonObject { ["bio"] = "Late" },
        })).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal("bio", (string?)Assert.Single(stale["fields"]!.AsArray())!["field"]);
    }

    [Fact]
    public async Task Updating_a_new_variant_in_a_changeset_records_the_draft_field_revisions_and_emits_in_order()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
        var changeset = await Cs.CreateAsync(host, "New variant");

        var written = (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["bio"] = "Biografi" }, "nb"))
            .Expect(HttpStatusCode.OK).Json;
        var revision = (long)written["entry"]!["sys"]!["revision"]!;
        Assert.Equal(revision, (long)written["draft"]!["revision"]!);

        var events = await EventsAsync(host, Guid.Parse(author));
        var order = events.Where(e => e.Changeset == changeset
            && (e.Type == "entry.variantCreated" || (e.Type == "entry.draftSaved" && (long)e.Payload["revision"]! == revision)))
            .Select(e => e.Type).ToList();
        Assert.Equal(["entry.variantCreated", "entry.draftSaved"], order);
        var variant = events.Single(e => e.Changeset == changeset && e.Type == "entry.variantCreated").Payload;
        Assert.Equal("nb", (string?)variant["locale"]);
        Assert.Null((string?)variant["from"]);

        var draftFields = JsonNode.Parse((await Database.ScalarTextAsync(host,
            "SELECT field_revisions::text FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb'",
            Guid.Parse(author), Guid.Parse(changeset)))!)!.AsObject();
        Assert.Equal(revision, (long)draftFields["bio"]!);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(author)));
    }

    [Fact]
    public async Task Carrying_a_matched_list_bumps_each_carried_part_row_and_emits_written_then_carried_events()
    {
        await using var host = await Hosts.StartAsync();
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en", "inv-a")) },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a")) },
        })).Expect(HttpStatusCode.Created);

        var written = (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en", "inv-b") }),
        })).Expect(HttpStatusCode.OK).Json;
        var revision = (long)written["entry"]!["sys"]!["revision"]!;
        var other = Assert.Single(written["otherLocales"]!.AsArray())!;
        Assert.Equal("nb", (string?)other["locale"]);
        Assert.Equal(revision, (long)other["revision"]!);
        Assert.Contains("inputs", JsonAssert.Strings(other["changedFields"]));

        var events = await DraftSavedEventsAsync(host, Guid.Parse(id), revision);
        Assert.Equal(2, events.Count);
        Assert.Equal("en", (string?)events[0]["locale"]);
        Assert.Equal(["inputs"], JsonAssert.Strings(events[0]["fields"]));
        Assert.Equal("nb", (string?)events[1]["locale"]);
        Assert.Equal(["inputs"], JsonAssert.Strings(events[1]["fields"]));

        foreach (var locale in new[] { "en", "nb" })
        {
            Assert.Equal(revision, await Database.ScalarAsync(host,
                "SELECT revision FROM aronia.parts WHERE entry_id = $1 AND locale = $2", Guid.Parse(id), locale));
            var fields = JsonNode.Parse((await Database.ScalarTextAsync(host,
                "SELECT field_revisions::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", Guid.Parse(id), locale))!)!.AsObject();
            Assert.Equal(revision, (long)fields["inputs"]!);
        }

        // One projection writes both languages' shared draft documents with the carried item.
        Assert.Equal(2, await Database.ScalarAsync(host, """
            SELECT count(*) FROM aronia.draft_documents
            WHERE entry_id = $1 AND locale IN ('en', 'nb')
              AND layer_id = '00000000-0000-0000-0000-000000000000'
              AND jsonb_array_length(doc->'fields'->'inputs') = 2
            """, Guid.Parse(id)));
    }
}
